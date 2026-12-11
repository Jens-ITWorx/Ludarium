using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using Ludarium.Application;
using Ludarium.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Ludarium.Infrastructure;

public sealed partial class PostgresStore(NpgsqlDataSource dataSource) : ILudariumStore, ICatalogStore,
    ILibraryExperienceStore, IGameDataVaultStore, IBrowserPlayStore, IFirmwareStore, IEmulatorSettingsStore
{
    public const int CurrentSchemaVersion = 31;

    /// <summary>
    /// The oldest schema version whose application code can still run against the schema this code
    /// produces. Raise it to <see cref="CurrentSchemaVersion"/> whenever a migration is not purely
    /// additive (renamed or dropped columns, changed JSON shapes, rewritten data). Migration 28 only
    /// adds indexes, migration 29 only adds the game-merge history table and migration 30 only adds the
    /// emulator settings tables, so code built for schema 27 remains compatible and a rollback stays ready.
    /// </summary>
    public const int MinimumCompatibleSchemaVersion = 27;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task InitializeAsync(CancellationToken ct)
    {
        const string sql = """
        CREATE TABLE IF NOT EXISTS schema_versions(version int PRIMARY KEY, applied_at timestamptz NOT NULL);
        INSERT INTO schema_versions VALUES (1, now()) ON CONFLICT DO NOTHING;
        CREATE TABLE IF NOT EXISTS library_roots(id uuid PRIMARY KEY, data jsonb NOT NULL, name text NOT NULL, path text NOT NULL UNIQUE, updated_at timestamptz NOT NULL DEFAULT now());
        CREATE TABLE IF NOT EXISTS scan_runs(id uuid PRIMARY KEY, library_id uuid NOT NULL, idempotency_key text NULL, data jsonb NOT NULL, created_at timestamptz NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_scan_idempotency ON scan_runs(idempotency_key) WHERE idempotency_key IS NOT NULL;
        CREATE TABLE IF NOT EXISTS content_blobs(id uuid PRIMARY KEY, size bigint NOT NULL, sha256 char(64) NOT NULL, data jsonb NOT NULL, UNIQUE(size, sha256));
        CREATE TABLE IF NOT EXISTS artifacts(id uuid PRIMARY KEY, library_id uuid NOT NULL, relative_path text NOT NULL, size bigint NOT NULL, sha256 char(64), data jsonb NOT NULL, updated_at timestamptz NOT NULL, UNIQUE(library_id, relative_path));
        ALTER TABLE artifacts ADD COLUMN IF NOT EXISTS sha1 char(40);
        ALTER TABLE artifacts ADD COLUMN IF NOT EXISTS crc32 char(8);
        CREATE INDEX IF NOT EXISTS ix_artifacts_search ON artifacts(library_id, relative_path);
        CREATE INDEX IF NOT EXISTS ix_artifacts_hash ON artifacts(size, sha256) WHERE sha256 IS NOT NULL;
        CREATE TABLE IF NOT EXISTS artifact_evidence(id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, artifact_id uuid NOT NULL, data jsonb NOT NULL, created_at timestamptz NOT NULL DEFAULT now());
        CREATE TABLE IF NOT EXISTS archive_members(id uuid PRIMARY KEY, artifact_id uuid NOT NULL, sequence int NOT NULL DEFAULT 0, path text NOT NULL, data jsonb NOT NULL);
        ALTER TABLE archive_members ADD COLUMN IF NOT EXISTS sequence int NOT NULL DEFAULT 0;
        ALTER TABLE archive_members DROP CONSTRAINT IF EXISTS archive_members_artifact_id_path_key;
        CREATE TABLE IF NOT EXISTS bundles(id uuid PRIMARY KEY, data jsonb NOT NULL, updated_at timestamptz NOT NULL DEFAULT now());
        CREATE TABLE IF NOT EXISTS review_items(id uuid PRIMARY KEY, state text NOT NULL, data jsonb NOT NULL, updated_at timestamptz NOT NULL DEFAULT now());
        CREATE INDEX IF NOT EXISTS ix_review_open ON review_items(state) WHERE state <> 'Resolved';
        CREATE TABLE IF NOT EXISTS findings(id uuid PRIMARY KEY, data jsonb NOT NULL, created_at timestamptz NOT NULL);
        CREATE TABLE IF NOT EXISTS integrity_snapshots(id uuid PRIMARY KEY, name text NOT NULL, data jsonb NOT NULL, created_at timestamptz NOT NULL);
        CREATE TABLE IF NOT EXISTS audit_events(id uuid PRIMARY KEY, data jsonb NOT NULL, created_at timestamptz NOT NULL);
        CREATE TABLE IF NOT EXISTS metadata_claims(id uuid PRIMARY KEY, entity_type text NOT NULL, entity_id uuid NOT NULL, field text NOT NULL, manual_lock boolean NOT NULL, data jsonb NOT NULL, created_at timestamptz NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_claim_target ON metadata_claims(entity_type,entity_id,field,created_at DESC);
        CREATE TABLE IF NOT EXISTS games(id uuid PRIMARY KEY, title text NOT NULL, version bigint NOT NULL, data jsonb NOT NULL, updated_at timestamptz NOT NULL DEFAULT now());
        CREATE TABLE IF NOT EXISTS releases(id uuid PRIMARY KEY, game_id uuid NOT NULL, title text NOT NULL, version bigint NOT NULL, data jsonb NOT NULL, updated_at timestamptz NOT NULL DEFAULT now());
        CREATE INDEX IF NOT EXISTS ix_releases_game ON releases(game_id);
        CREATE TABLE IF NOT EXISTS resolutions(id uuid PRIMARY KEY, review_item_id uuid NOT NULL, data jsonb NOT NULL, undone_at timestamptz, created_at timestamptz NOT NULL);
        CREATE TABLE IF NOT EXISTS catalog_sources(id uuid PRIMARY KEY, name text NOT NULL, format text NOT NULL, version text NOT NULL, data jsonb NOT NULL, updated_at timestamptz NOT NULL DEFAULT now());
        CREATE TABLE IF NOT EXISTS catalog_entries(id uuid PRIMARY KEY, source_id uuid NOT NULL, identity text NOT NULL, size bigint, sha256 char(64), sha1 char(40), crc32 char(8), data jsonb NOT NULL, UNIQUE(source_id, identity));
        CREATE INDEX IF NOT EXISTS ix_catalog_hashes ON catalog_entries(sha256,sha1,crc32);
        CREATE TABLE IF NOT EXISTS match_candidates(id uuid PRIMARY KEY, artifact_id uuid NOT NULL, catalog_entry_id uuid NOT NULL, state text NOT NULL, data jsonb NOT NULL, created_at timestamptz NOT NULL, UNIQUE(artifact_id,catalog_entry_id));
        CREATE TABLE IF NOT EXISTS jobs(id uuid PRIMARY KEY, kind text NOT NULL, state text NOT NULL, payload jsonb NOT NULL, priority int NOT NULL DEFAULT 0, lease_owner text, lease_until timestamptz, attempts int NOT NULL DEFAULT 0, scheduled_at timestamptz NOT NULL DEFAULT now());
        CREATE INDEX IF NOT EXISTS ix_jobs_runnable ON jobs(priority DESC, scheduled_at) WHERE state IN ('Queued','Leased');
        -- Migrations 2 and 3 are one-time whole-table dedupes. They used to run unguarded on every
        -- startup, scanning all review items and all evidence each boot; the guard keeps them one-shot.
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM schema_versions WHERE version=2) THEN
                WITH ranked AS (
                    SELECT id,row_number() OVER (PARTITION BY coalesce((data->>'payloadJson')::jsonb->>'id',(data->>'payloadJson')::jsonb->>'Id',id::text) ORDER BY updated_at DESC,id) AS position
                    FROM review_items WHERE data->>'reason'='Unknown content'
                ) DELETE FROM review_items WHERE id IN (SELECT id FROM ranked WHERE position>1);
                INSERT INTO schema_versions VALUES (2, now());
            END IF;
        END
        $migration$;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM schema_versions WHERE version=3) THEN
                WITH ranked AS (
                    SELECT id,row_number() OVER (PARTITION BY artifact_id,data->>'kind',data->>'value',data->>'source',data->>'sourceVersion' ORDER BY created_at,id) AS position
                    FROM artifact_evidence
                ) DELETE FROM artifact_evidence WHERE id IN (SELECT id FROM ranked WHERE position>1);
                INSERT INTO schema_versions VALUES (3, now());
            END IF;
        END
        $migration$;
        INSERT INTO schema_versions VALUES (4, now()) ON CONFLICT DO NOTHING;
        CREATE EXTENSION IF NOT EXISTS pg_trgm;
        CREATE INDEX IF NOT EXISTS ix_artifacts_path_trgm ON artifacts USING gin(relative_path gin_trgm_ops);
        INSERT INTO schema_versions VALUES (5, now()) ON CONFLICT DO NOTHING;
        CREATE TABLE IF NOT EXISTS operational_settings(id smallint PRIMARY KEY CHECK(id=1), version bigint NOT NULL, data jsonb NOT NULL, updated_at timestamptz NOT NULL DEFAULT now());
        INSERT INTO schema_versions VALUES (6, now()) ON CONFLICT DO NOTHING;
        CREATE TABLE IF NOT EXISTS review_operations(id uuid PRIMARY KEY, data jsonb NOT NULL, undone_at timestamptz, created_at timestamptz NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_review_operations_active ON review_operations(created_at DESC) WHERE undone_at IS NULL;
        INSERT INTO schema_versions VALUES (7, now()) ON CONFLICT DO NOTHING;
        CREATE TABLE IF NOT EXISTS game_artwork(id uuid PRIMARY KEY, game_id uuid NOT NULL, selected boolean NOT NULL, quality_score numeric(5,2) NOT NULL, data jsonb NOT NULL, updated_at timestamptz NOT NULL DEFAULT now());
        CREATE UNIQUE INDEX IF NOT EXISTS ux_game_artwork_selected ON game_artwork(game_id) WHERE selected;
        CREATE INDEX IF NOT EXISTS ix_game_artwork_quality ON game_artwork(quality_score,game_id);
        INSERT INTO schema_versions VALUES (8, now()) ON CONFLICT DO NOTHING;
        ALTER TABLE jobs ADD COLUMN IF NOT EXISTS data jsonb;
        ALTER TABLE jobs ADD COLUMN IF NOT EXISTS idempotency_key text;
        CREATE UNIQUE INDEX IF NOT EXISTS ux_jobs_idempotency ON jobs(idempotency_key) WHERE idempotency_key IS NOT NULL;
        INSERT INTO schema_versions VALUES (9, now()) ON CONFLICT DO NOTHING;
        CREATE TABLE IF NOT EXISTS provider_snapshots(id uuid PRIMARY KEY, provider text NOT NULL UNIQUE, data jsonb NOT NULL, updated_at timestamptz NOT NULL DEFAULT now());
        INSERT INTO schema_versions VALUES (10, now()) ON CONFLICT DO NOTHING;
        CREATE TABLE IF NOT EXISTS game_library_links(library_id uuid NOT NULL, game_id uuid NOT NULL, PRIMARY KEY(library_id,game_id));
        CREATE INDEX IF NOT EXISTS ix_game_library_game ON game_library_links(game_id);
        INSERT INTO schema_versions VALUES (11, now()) ON CONFLICT DO NOTHING;
        CREATE TABLE IF NOT EXISTS artifact_overrides(artifact_id uuid PRIMARY KEY, data jsonb NOT NULL, updated_at timestamptz NOT NULL DEFAULT now());
        INSERT INTO schema_versions VALUES (12, now()) ON CONFLICT DO NOTHING;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM schema_versions WHERE version=13) THEN
                WITH support AS (
                    SELECT id FROM artifacts
                    WHERE relative_path ~* '(^|/)(tools?|emulators?|retroarch|bios|firmware|steam|steamapps|depotcache|trainers?|cheats?|crack|redist|redistributables|vcredist|directx|dotnet|support|manuals?|documentation|patches?|updates?)(/|$)'
                       OR relative_path ~* '^PC/(FMT-v[0-9]|Steam(/|$)|[^/]*(DLC[[:space:]._-]*Unlocker|Mod[[:space:]._-]*Manager|Save[[:space:]._-]*Editor)[^/]*/?)'
                ), ignored AS (
                    UPDATE artifacts a SET data=jsonb_set(jsonb_set(jsonb_set(jsonb_set(a.data,
                        '{state}','3'::jsonb),'{mediaType}','6'::jsonb),'{confidence}','4'::jsonb),'{platform}','null'::jsonb),updated_at=now()
                    FROM support s WHERE a.id=s.id RETURNING a.id
                )
                UPDATE review_items r SET state='Resolved',
                    data=jsonb_set(jsonb_set(r.data,'{state}',to_jsonb(2)),'{resolution}','"Ignored non-game content"'::jsonb),updated_at=now()
                WHERE r.state<>'Resolved' AND r.data->>'reason'='Unknown content'
                  AND EXISTS (SELECT 1 FROM ignored i WHERE r.data->>'payloadJson' ILIKE '%' || i.id::text || '%');
                INSERT INTO schema_versions VALUES (13, now());
            END IF;
        END
        $migration$;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM schema_versions WHERE version=14) THEN
                UPDATE games
                SET title='Burnout Legends',
                    data=jsonb_set(data,'{title}','"Burnout Legends"'::jsonb),
                    updated_at=now()
                WHERE title='Burnout Lege';
                UPDATE releases
                SET title='Burnout Legends',
                    data=jsonb_set(data,'{title}','"Burnout Legends"'::jsonb),
                    updated_at=now()
                WHERE title='Burnout Lege';
                INSERT INTO schema_versions VALUES (14, now());
            END IF;
        END
        $migration$;
        CREATE TABLE IF NOT EXISTS wishlist_items(
            id uuid PRIMARY KEY,
            game_id uuid NULL,
            title text NOT NULL,
            platform text NULL,
            priority int NOT NULL,
            version bigint NOT NULL,
            data jsonb NOT NULL,
            created_at timestamptz NOT NULL,
            updated_at timestamptz NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_wishlist_game ON wishlist_items(game_id) WHERE game_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS ix_wishlist_search ON wishlist_items USING gin(title gin_trgm_ops);
        CREATE INDEX IF NOT EXISTS ix_wishlist_order ON wishlist_items(priority DESC, updated_at DESC);
        INSERT INTO schema_versions VALUES (15, now()) ON CONFLICT DO NOTHING;
        ALTER TABLE wishlist_items ADD COLUMN IF NOT EXISTS status int NOT NULL DEFAULT 0;
        ALTER TABLE wishlist_items ADD COLUMN IF NOT EXISTS release_date timestamptz NULL;
        CREATE INDEX IF NOT EXISTS ix_wishlist_status ON wishlist_items(status, priority DESC, updated_at DESC);
        INSERT INTO schema_versions VALUES (16, now()) ON CONFLICT DO NOTHING;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM schema_versions WHERE version=17) THEN
                WITH ranked AS (
                    SELECT id,row_number() OVER (
                        PARTITION BY game_id,coalesce(data->>'sha256',''),coalesce(data->>'source',''),coalesce(data->>'provider','')
                        ORDER BY selected DESC,updated_at DESC,id DESC) AS position
                    FROM game_artwork
                ) DELETE FROM game_artwork WHERE id IN (SELECT id FROM ranked WHERE position>1);
                INSERT INTO schema_versions VALUES (17, now());
            END IF;
        END
        $migration$;
        CREATE TABLE IF NOT EXISTS game_collections(
            id uuid PRIMARY KEY,
            name text NOT NULL,
            kind int NOT NULL,
            version bigint NOT NULL,
            data jsonb NOT NULL,
            created_at timestamptz NOT NULL,
            updated_at timestamptz NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_game_collections_name ON game_collections(lower(name));
        CREATE INDEX IF NOT EXISTS ix_game_collections_order ON game_collections(kind,updated_at DESC);
        CREATE TABLE IF NOT EXISTS game_collection_members(
            collection_id uuid NOT NULL,
            game_id uuid NOT NULL,
            added_at timestamptz NOT NULL,
            PRIMARY KEY(collection_id,game_id));
        CREATE INDEX IF NOT EXISTS ix_game_collection_members_game ON game_collection_members(game_id);
        CREATE TABLE IF NOT EXISTS game_tags(
            id uuid PRIMARY KEY,
            game_id uuid NOT NULL,
            normalized_name text NOT NULL,
            data jsonb NOT NULL,
            created_at timestamptz NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_game_tags_identity ON game_tags(game_id,normalized_name,coalesce(data->>'sourceType',''),coalesce(data->>'sourceId',''));
        CREATE INDEX IF NOT EXISTS ix_game_tags_name ON game_tags(normalized_name,game_id);
        CREATE TABLE IF NOT EXISTS game_user_states(
            game_id uuid PRIMARY KEY,
            status int NOT NULL,
            favorite boolean NOT NULL,
            version bigint NOT NULL,
            data jsonb NOT NULL,
            updated_at timestamptz NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_game_user_states_filter ON game_user_states(favorite,status,updated_at DESC);
        CREATE TABLE IF NOT EXISTS game_relations(
            id uuid PRIMARY KEY,
            game_id uuid NOT NULL,
            kind int NOT NULL,
            related_game_id uuid NULL,
            artifact_id uuid NULL,
            data jsonb NOT NULL,
            created_at timestamptz NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_game_relations_game ON game_relations(game_id,kind);
        CREATE TABLE IF NOT EXISTS game_media(
            id uuid PRIMARY KEY,
            game_id uuid NOT NULL,
            kind int NOT NULL,
            app_owned boolean NOT NULL,
            selected boolean NOT NULL,
            data jsonb NOT NULL,
            created_at timestamptz NOT NULL,
            updated_at timestamptz NOT NULL DEFAULT now());
        CREATE INDEX IF NOT EXISTS ix_game_media_game ON game_media(game_id,kind,selected DESC,created_at);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_game_media_selected ON game_media(game_id,kind) WHERE selected;
        CREATE TABLE IF NOT EXISTS game_achievement_progress(
            game_id uuid PRIMARY KEY,
            provider text NOT NULL,
            data jsonb NOT NULL,
            updated_at timestamptz NOT NULL);
        CREATE TABLE IF NOT EXISTS platform_definitions(
            id text PRIMARY KEY,
            custom boolean NOT NULL,
            enabled boolean NOT NULL,
            version bigint NOT NULL,
            data jsonb NOT NULL,
            updated_at timestamptz NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_platform_definitions_order ON platform_definitions(custom,enabled,id);
        INSERT INTO schema_versions VALUES (18, now()) ON CONFLICT DO NOTHING;
        CREATE TABLE IF NOT EXISTS game_artifact_links(
            game_id uuid NOT NULL,
            artifact_id uuid NOT NULL,
            source text NOT NULL,
            created_at timestamptz NOT NULL,
            PRIMARY KEY(game_id,artifact_id));
        CREATE INDEX IF NOT EXISTS ix_game_artifact_links_artifact ON game_artifact_links(artifact_id,game_id);
        INSERT INTO game_artifact_links(game_id,artifact_id,source,created_at)
        SELECT m.entity_id,a.id,'directory-evidence',now()
        FROM metadata_claims m
        JOIN artifacts a ON a.library_id=(m.data->>'sourceId')::uuid
                        AND a.relative_path=m.data#>>'{evidence,0,value}'
        WHERE m.entity_type='Game' AND m.field='title'
          AND m.data->>'sourceType'='DirectoryInference'
        ON CONFLICT DO NOTHING;
        CREATE TABLE IF NOT EXISTS browser_play_sessions(
            id uuid PRIMARY KEY,
            game_id uuid NOT NULL,
            artifact_id uuid NOT NULL,
            state int NOT NULL,
            expires_at timestamptz NOT NULL,
            data jsonb NOT NULL,
            created_at timestamptz NOT NULL,
            updated_at timestamptz NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_browser_play_sessions_active ON browser_play_sessions(state,expires_at);
        INSERT INTO schema_versions VALUES (19, now()) ON CONFLICT DO NOTHING;
        CREATE TABLE IF NOT EXISTS game_data_entries(
            id uuid PRIMARY KEY,
            game_id uuid NOT NULL,
            kind int NOT NULL,
            current_revision_id uuid NOT NULL,
            version bigint NOT NULL,
            data jsonb NOT NULL,
            created_at timestamptz NOT NULL,
            updated_at timestamptz NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_game_data_entries_game ON game_data_entries(game_id,kind,updated_at DESC,id);
        CREATE TABLE IF NOT EXISTS game_data_revisions(
            id uuid PRIMARY KEY,
            entry_id uuid NOT NULL REFERENCES game_data_entries(id) ON DELETE CASCADE,
            sequence int NOT NULL,
            sha256 text NOT NULL,
            length bigint NOT NULL,
            data jsonb NOT NULL,
            created_at timestamptz NOT NULL,
            UNIQUE(entry_id,sequence));
        CREATE INDEX IF NOT EXISTS ix_game_data_revisions_entry ON game_data_revisions(entry_id,sequence DESC);
        INSERT INTO schema_versions VALUES (20, now()) ON CONFLICT DO NOTHING;
        ALTER TABLE releases ADD COLUMN IF NOT EXISTS origin int NOT NULL DEFAULT 0;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM schema_versions WHERE version=21) THEN
                UPDATE releases r SET origin=1
                WHERE EXISTS (
                    SELECT 1 FROM audit_events a
                    WHERE a.data->>'action'='ReleaseCreated' AND a.data->>'targetId'=r.id::text);
                UPDATE releases SET data=jsonb_set(data,'{origin}',to_jsonb(origin),true);
                INSERT INTO schema_versions VALUES (21, now());
            END IF;
        END
        $migration$;
        ALTER TABLE games ADD COLUMN IF NOT EXISTS origin int NOT NULL DEFAULT 0;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM schema_versions WHERE version=22) THEN
                UPDATE games g SET origin=1
                WHERE NOT EXISTS (SELECT 1 FROM game_library_links l WHERE l.game_id=g.id)
                  AND NOT EXISTS (SELECT 1 FROM game_artifact_links l WHERE l.game_id=g.id)
                  AND EXISTS (
                    SELECT 1 FROM audit_events a
                    WHERE a.data->>'action'='GameCreated' AND a.data->>'targetId'=g.id::text);
                UPDATE games SET data=jsonb_set(data,'{origin}',to_jsonb(origin),true);
                INSERT INTO schema_versions VALUES (22, now());
            END IF;
        END
        $migration$;
        CREATE TABLE IF NOT EXISTS firmware_assets(
            id uuid PRIMARY KEY, platform text NOT NULL, slot text NOT NULL, selected boolean NOT NULL,
            version bigint NOT NULL, data jsonb NOT NULL, created_at timestamptz NOT NULL, updated_at timestamptz NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_firmware_selected ON firmware_assets(platform,slot) WHERE selected;
        INSERT INTO schema_versions VALUES (23, now()) ON CONFLICT DO NOTHING;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM schema_versions WHERE version=24) THEN
                -- Resolving a review wrote the state's name into the record while the record stores
                -- the enum's ordinal, so every row it touched became unreadable and one of them was
                -- enough to fail the whole review list. The names are mapped back here.
                UPDATE review_items SET data=jsonb_set(data,'{state}',to_jsonb(
                    CASE data->>'state' WHEN 'Open' THEN 0 WHEN 'Deferred' THEN 1 ELSE 2 END))
                WHERE jsonb_typeof(data->'state')='string';
                INSERT INTO schema_versions VALUES (24, now());
            END IF;
        END
        $migration$;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM schema_versions WHERE version=25) THEN
                -- A title may have releases on several platforms. Keep one selected cover per
                -- game/platform pair instead of forcing a Windows and PS5 release to share art.
                DROP INDEX IF EXISTS ux_game_artwork_selected;
                CREATE UNIQUE INDEX ux_game_artwork_selected
                    ON game_artwork(game_id,coalesce(data->>'platform','')) WHERE selected;
                INSERT INTO schema_versions VALUES (25, now());
            END IF;
        END
        $migration$;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM schema_versions WHERE version=26) THEN
                -- A downloaded HTML landing page is evidence about the source archive, not game
                -- media. Keep the artifact and its evidence, but remove catalog materialisations
                -- that were derived exclusively from such pages.
                CREATE TEMP TABLE migration_26_web_only_games(id uuid PRIMARY KEY) ON COMMIT DROP;
                INSERT INTO migration_26_web_only_games
                SELECT g.id FROM games g
                WHERE g.origin=0
                  AND EXISTS (SELECT 1 FROM game_artifact_links l WHERE l.game_id=g.id)
                  AND NOT EXISTS (
                    SELECT 1 FROM game_artifact_links l JOIN artifacts a ON a.id=l.artifact_id
                    WHERE l.game_id=g.id AND a.relative_path !~* '\.html?$');

                UPDATE artifacts SET
                    data=jsonb_set(jsonb_set(jsonb_set(jsonb_set(data,
                        '{state}','3'::jsonb),'{mediaType}','6'::jsonb),'{confidence}','4'::jsonb),'{platform}','null'::jsonb),
                    updated_at=now()
                WHERE relative_path ~* '\.html?$';

                -- Blast Corps had one real N64 artifact and one 3DS download page. The latter
                -- incorrectly created a second platform release for the same game.
                DELETE FROM releases r
                WHERE r.game_id IN (SELECT game_id FROM game_artifact_links l JOIN artifacts a ON a.id=l.artifact_id
                    WHERE a.relative_path ~* '(^|/)3ds/Blast Corps.*/BLUEROMS\.WS\.html$')
                  AND lower(coalesce(r.data->>'platform',''))='3ds';

                DELETE FROM releases WHERE game_id IN (SELECT id FROM migration_26_web_only_games);
                DELETE FROM game_artwork WHERE game_id IN (SELECT id FROM migration_26_web_only_games);
                DELETE FROM game_collection_members WHERE game_id IN (SELECT id FROM migration_26_web_only_games);
                DELETE FROM game_tags WHERE game_id IN (SELECT id FROM migration_26_web_only_games);
                DELETE FROM game_user_states WHERE game_id IN (SELECT id FROM migration_26_web_only_games);
                DELETE FROM game_relations WHERE game_id IN (SELECT id FROM migration_26_web_only_games);
                DELETE FROM game_media WHERE game_id IN (SELECT id FROM migration_26_web_only_games);
                DELETE FROM game_achievement_progress WHERE game_id IN (SELECT id FROM migration_26_web_only_games);
                DELETE FROM game_library_links WHERE game_id IN (SELECT id FROM migration_26_web_only_games);
                DELETE FROM game_artifact_links WHERE game_id IN (SELECT id FROM migration_26_web_only_games);
                DELETE FROM games WHERE id IN (SELECT id FROM migration_26_web_only_games);

                -- Repair known legacy truncations only when the operator has not locked the title.
                CREATE TEMP TABLE migration_26_titles(old_title text PRIMARY KEY,new_title text NOT NULL) ON COMMIT DROP;
                INSERT INTO migration_26_titles VALUES
                    ('Burnout Lege','Burnout Legends'),
                    ('Cities - Skyli','Cities - Skylines'),
                    ('Crash Bandicoot™ N','Crash Bandicoot N. Sane Trilogy'),
                    ('Mario Kart','Mario Kart Wii'),
                    ('Super Mario Bros','Super Mario Bros. Wonder');
                UPDATE games g SET title=t.new_title,data=jsonb_set(g.data,'{title}',to_jsonb(t.new_title)),updated_at=now()
                FROM migration_26_titles t
                WHERE g.title=t.old_title AND NOT EXISTS (
                    SELECT 1 FROM metadata_claims m WHERE m.entity_type='Game' AND m.entity_id=g.id
                    AND m.field='title' AND m.manual_lock);
                UPDATE releases r SET title=g.title,data=jsonb_set(r.data,'{title}',to_jsonb(g.title)),updated_at=now()
                FROM games g,migration_26_titles t
                WHERE r.game_id=g.id AND g.title=t.new_title AND r.title=t.old_title;

                INSERT INTO schema_versions VALUES (26, now());
            END IF;
        END
        $migration$;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM schema_versions WHERE version=27) THEN
                -- One legacy Blast Corps identity points only at an N64 artifact but retained a
                -- stale 3DS release. Remove only that impossible derived release; the N64 record,
                -- source link and all evidence remain intact.
                DELETE FROM releases r USING games g
                WHERE r.game_id=g.id AND g.origin=0 AND g.title='Blast Corps'
                  AND lower(coalesce(r.data->>'platform',''))='3ds'
                  AND EXISTS (SELECT 1 FROM game_artifact_links l JOIN artifacts a ON a.id=l.artifact_id
                    WHERE l.game_id=g.id AND lower(coalesce(a.data->>'platform',''))='n64')
                  AND NOT EXISTS (SELECT 1 FROM game_artifact_links l JOIN artifacts a ON a.id=l.artifact_id
                    WHERE l.game_id=g.id AND lower(coalesce(a.data->>'platform',''))='3ds' AND a.data->>'state'='0');
                INSERT INTO schema_versions VALUES (27, now());
            END IF;
        END
        $migration$;
        -- Indexes for hot lookups that previously scanned whole tables: the evidence dedupe in
        -- UpsertArtifactAsync/MarkArtifactIgnoredAsync and artifact details (evidence, archive members,
        -- findings and bundle membership). The evidence index stops at the short kind column: values
        -- come from scanned files (MSI properties, summaries) and can exceed the B-tree row limit, which
        -- would make an ordinary scan fail on insert.
        CREATE INDEX IF NOT EXISTS ix_artifact_evidence_artifact ON artifact_evidence(artifact_id,(data->>'kind'));
        CREATE INDEX IF NOT EXISTS ix_archive_members_artifact ON archive_members(artifact_id,sequence);
        CREATE INDEX IF NOT EXISTS ix_findings_artifact ON findings((data->>'artifactId'));
        CREATE INDEX IF NOT EXISTS ix_bundles_members ON bundles USING gin((data->'members') jsonb_path_ops);
        -- The scan worker polls for the oldest runnable scan (ScanRuns.RunnableStates) while idle.
        CREATE INDEX IF NOT EXISTS ix_scan_runs_runnable ON scan_runs(created_at) WHERE data->>'state' IN ('0','1','2','3','5');
        INSERT INTO schema_versions VALUES (28, now()) ON CONFLICT DO NOTHING;
        -- Game merges with the exact before and after state of every row they touched (ADR 0084).
        CREATE TABLE IF NOT EXISTS game_merges(id uuid PRIMARY KEY, data jsonb NOT NULL, undone_at timestamptz, created_at timestamptz NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_game_merges_created ON game_merges(created_at DESC);
        INSERT INTO schema_versions VALUES (29, now()) ON CONFLICT DO NOTHING;
        -- Emulator settings per platform and per game (ADR 0089).
        CREATE TABLE IF NOT EXISTS emulator_platform_settings(platform text PRIMARY KEY, version bigint NOT NULL, data jsonb NOT NULL, updated_at timestamptz NOT NULL);
        CREATE TABLE IF NOT EXISTS emulator_game_settings(game_id uuid PRIMARY KEY, version bigint NOT NULL, data jsonb NOT NULL, updated_at timestamptz NOT NULL);
        INSERT INTO schema_versions VALUES (30, now()) ON CONFLICT DO NOTHING;
        -- The administrator's password hash and signed-in sessions (ADR 0093). Additive: an older release ignores both.
        CREATE TABLE IF NOT EXISTS admin_credentials(id int PRIMARY KEY CHECK (id = 1), password_hash text NOT NULL, updated_at timestamptz NOT NULL);
        CREATE TABLE IF NOT EXISTS admin_sessions(id uuid PRIMARY KEY, token_hash text NOT NULL UNIQUE, created_at timestamptz NOT NULL, expires_at timestamptz NOT NULL, remembered boolean NOT NULL);
        INSERT INTO schema_versions VALUES (31, now()) ON CONFLICT DO NOTHING;
        """;
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(ct);
        await RecordSchemaCompatibilityAsync(ct);
        await SeedBuiltInPlatformsAsync(ct);
    }

    // The newest code that touched the database records the oldest code that may still run against
    // it, so a rolled-back image can tell an additive newer schema from an incompatible one. Older
    // code never lowers the marker written by newer code.
    private async Task RecordSchemaCompatibilityAsync(CancellationToken ct)
    {
        await using var batch = dataSource.CreateBatch();
        batch.BatchCommands.Add(new NpgsqlBatchCommand("""
            CREATE TABLE IF NOT EXISTS schema_compatibility(id int PRIMARY KEY CHECK (id=1), schema_version int NOT NULL,
                minimum_compatible_version int NOT NULL, updated_at timestamptz NOT NULL)
            """));
        var upsert = new NpgsqlBatchCommand("""
            INSERT INTO schema_compatibility(id,schema_version,minimum_compatible_version,updated_at)
            SELECT 1,$1,$2,now() WHERE $1 >= (SELECT coalesce(max(version),0) FROM schema_versions)
            ON CONFLICT (id) DO UPDATE SET schema_version=EXCLUDED.schema_version,
                minimum_compatible_version=EXCLUDED.minimum_compatible_version, updated_at=EXCLUDED.updated_at
            WHERE schema_compatibility.schema_version <= EXCLUDED.schema_version
            """);
        upsert.Parameters.AddWithValue(CurrentSchemaVersion);
        upsert.Parameters.AddWithValue(MinimumCompatibleSchemaVersion);
        batch.BatchCommands.Add(upsert);
        await batch.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> GetSchemaVersionAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT max(version) FROM schema_versions");
        var value = await command.ExecuteScalarAsync(ct);
        return value is null or DBNull ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Reads the applied schema version and, when newer code recorded one, the oldest schema version
    /// whose code may still run against it. Used by readiness so a rollback is judged precisely.
    /// </summary>
    public async Task<SchemaCompatibilityState> GetSchemaCompatibilityAsync(CancellationToken ct)
    {
        // A marker written for a different version than the one applied is stale and is ignored.
        await using var command = dataSource.CreateCommand("""
            SELECT v.version, c.minimum_compatible_version
            FROM (SELECT coalesce(max(version),0) AS version FROM schema_versions) v
            LEFT JOIN schema_compatibility c ON c.id=1 AND c.schema_version=v.version
            """);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var version = reader.GetInt32(0);
        int? minimum = reader.IsDBNull(1) ? null : reader.GetInt32(1);
        return new SchemaCompatibilityState(version, minimum);
    }

    public Task<IReadOnlyList<LibraryRoot>> ListLibrariesAsync(CancellationToken ct) => ListJsonAsync<LibraryRoot>("SELECT data FROM library_roots ORDER BY name", ct);
    public Task<LibraryRoot?> GetLibraryAsync(Guid id, CancellationToken ct) => SingleJsonAsync<LibraryRoot>("SELECT data FROM library_roots WHERE id=$1", id, ct);
    public async Task<IReadOnlyList<LibraryHealthSummary>> ListLibraryHealthAsync(CancellationToken ct)
    {
        const string sql = """
            SELECT l.id,coalesce(a.artifacts,0),coalesce(g.games,0),coalesce(a.bytes,0),coalesce(a.platforms,ARRAY[]::text[]),
                s.last_full,s.last_incremental,a.hashed,a.unhashed_bytes,s.last_integrity
            FROM library_roots l
            LEFT JOIN LATERAL (
                SELECT count(*)::bigint artifacts,coalesce(sum(size),0)::bigint bytes,count(sha256) hashed,
                    coalesce(sum(size) FILTER (WHERE sha256 IS NULL),0)::bigint unhashed_bytes,
                    array_agg(DISTINCT data->>'platform') FILTER (WHERE data->>'platform' IS NOT NULL) platforms
                FROM artifacts WHERE library_id=l.id AND data->>'state'='0'
            ) a ON true
            LEFT JOIN LATERAL (SELECT count(*)::bigint games FROM game_library_links WHERE library_id=l.id) g ON true
            LEFT JOIN LATERAL (
                SELECT max((data->>'finishedAt')::timestamptz) FILTER (WHERE data->>'mode' IN ('1','2') AND data->>'state'='6') last_full,
                    max((data->>'finishedAt')::timestamptz) FILTER (WHERE data->>'mode'='0' AND data->>'state'='6') last_incremental,
                    max((data->>'finishedAt')::timestamptz) FILTER (WHERE data->>'mode'='2' AND data->>'state'='6') last_integrity
                FROM scan_runs WHERE library_id=l.id
            ) s ON true
            ORDER BY l.name
            """;
        await using var command = dataSource.CreateCommand(sql);
        var result = new List<LibraryHealthSummary>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result.Add(new(reader.GetGuid(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
                reader.GetFieldValue<string[]>(4), reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
                reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6), reader.GetInt64(7), reader.GetInt64(8),
                reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9)));
        return result;
    }
    public async Task UpsertLibraryAsync(LibraryRoot root, CancellationToken ct) => await ExecuteAsync("INSERT INTO library_roots(id,data,name,path) VALUES($1,$2,$3,$4) ON CONFLICT(id) DO UPDATE SET data=excluded.data,name=excluded.name,path=excluded.path,updated_at=now()", ct, root.Id, Json(root), root.Name, root.Path);

    public async Task<ScanRun> CreateScanAsync(Guid libraryId, ScanMode mode, string? key, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(key))
        {
            await using var existing = dataSource.CreateCommand("SELECT data FROM scan_runs WHERE idempotency_key=$1");
            existing.Parameters.AddWithValue(key);
            var found = await existing.ExecuteScalarAsync(ct) as string;
            if (found is not null) return Deserialize<ScanRun>(found);
        }
        var scan = new ScanRun(Guid.NewGuid(), libraryId, mode, ScanState.Queued, "Queued", 0, null, 0, null, null, false, DateTimeOffset.UtcNow);
        await ExecuteAsync("INSERT INTO scan_runs(id,library_id,idempotency_key,data,created_at) VALUES($1,$2,$3,$4,$5)", ct, scan.Id, libraryId, DbValue(key), Json(scan), scan.CreatedAt);
        return scan;
    }
    public Task<IReadOnlyList<ScanRun>> ListScansAsync(CancellationToken ct) => ListJsonAsync<ScanRun>("SELECT data FROM scan_runs ORDER BY created_at DESC LIMIT 100", ct);
    public Task<ScanRun?> GetNextRunnableScanAsync(CancellationToken ct) => SingleJsonAsync<ScanRun>(
        $"SELECT data FROM scan_runs WHERE data->>'state' IN ({ScanRuns.RunnableStateSqlList}) ORDER BY created_at,id LIMIT 1", ct);
    public Task<ScanRun?> GetScanAsync(Guid id, CancellationToken ct) => SingleJsonAsync<ScanRun>("SELECT data FROM scan_runs WHERE id=$1", id, ct);
    public async Task UpdateScanAsync(ScanRun scan, CancellationToken ct) => await ExecuteAsync("UPDATE scan_runs SET data=$2 WHERE id=$1", ct, scan.Id, Json(scan));
    public async Task<ScanControlResult> ControlScanAsync(Guid scanId, ScanControl control, CancellationToken ct)
    {
        // The state guard and the write are one statement: an API request racing the worker can
        // never pause, resume or cancel a scan that completed, failed or was cancelled meanwhile.
        var (state, stage) = ScanRuns.Target(control);
        await using var command = dataSource.CreateCommand($"""
            UPDATE scan_runs SET data=data || jsonb_build_object(
                'state',$2::int,'stage',$3::text,
                'cancellationRequested',$4::boolean OR coalesce((data->>'cancellationRequested')::boolean,false))
            WHERE id=$1 AND data->>'state' IN ({ScanRuns.AllowedSourceStateSqlList(control)}) RETURNING data
            """);
        command.Parameters.AddWithValue(scanId);
        command.Parameters.AddWithValue((int)state);
        command.Parameters.Add(new NpgsqlParameter { Value = stage, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.AddWithValue(control == ScanControl.Cancel);
        if (await command.ExecuteScalarAsync(ct) is string json) return new(ScanControlOutcome.Applied, Deserialize<ScanRun>(json));
        return await GetScanAsync(scanId, ct) is { } current
            ? new(ScanControlOutcome.NotAllowed, current)
            : new(ScanControlOutcome.NotFound, null);
    }
    public async Task<ScanRun?> UpdateScanProgressAsync(ScanRun progress, CancellationToken ct)
    {
        // One atomic statement both checkpoints the worker's counters and reads back the control
        // fields, so a pause or cancel written by the API in between is never overwritten.
        await using var command = dataSource.CreateCommand("""
            UPDATE scan_runs SET data=data || jsonb_build_object(
                'itemsCompleted',$2::bigint,'bytesCompleted',$3::bigint,'checkpoint',$4::text,
                'newItems',$5::bigint,'changedItems',$6::bigint,'movedItems',$7::bigint,'deletedItems',$8::bigint,
                'stage',CASE WHEN data->>'state' IN ('4','5') OR coalesce((data->>'cancellationRequested')::boolean,false)
                    THEN data->>'stage' ELSE $9::text END,
                'startedAt',coalesce(data->'startedAt',to_jsonb($10::timestamptz)))
            WHERE id=$1 RETURNING data
            """);
        command.Parameters.AddWithValue(progress.Id);
        command.Parameters.AddWithValue(progress.ItemsCompleted);
        command.Parameters.AddWithValue(progress.BytesCompleted);
        command.Parameters.Add(new NpgsqlParameter { Value = DbValue(progress.Checkpoint), NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.AddWithValue(progress.NewItems);
        command.Parameters.AddWithValue(progress.ChangedItems);
        command.Parameters.AddWithValue(progress.MovedItems);
        command.Parameters.AddWithValue(progress.DeletedItems);
        command.Parameters.Add(new NpgsqlParameter { Value = progress.Stage, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = DbValue(progress.StartedAt), NpgsqlDbType = NpgsqlDbType.TimestampTz });
        return await command.ExecuteScalarAsync(ct) is string json ? Deserialize<ScanRun>(json) : null;
    }

    public async Task UpsertArtifactAsync(Artifact artifact, ContentBlob? content, IReadOnlyList<Evidence> evidence, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        string? hash = null;
        if (content is not null)
        {
            hash = content.Sha256;
            await using var blob = new NpgsqlCommand("""
                INSERT INTO content_blobs(id,size,sha256,data) VALUES($1,$2,$3,$4)
                ON CONFLICT(size,sha256) DO UPDATE SET data=content_blobs.data || jsonb_strip_nulls(excluded.data)
                    || jsonb_build_object('id',content_blobs.id,'verifiedAt',greatest((content_blobs.data->>'verifiedAt')::timestamptz,(excluded.data->>'verifiedAt')::timestamptz))
                RETURNING id
                """, connection, transaction);
            Add(blob, content.Id, content.Size, content.Sha256, Json(content));
            var canonicalContentId = (Guid)(await blob.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException("Content identity could not be persisted."));
            artifact = artifact with { ContentBlobId = canonicalContentId };
        }
        await using var command = new NpgsqlCommand("INSERT INTO artifacts(id,library_id,relative_path,size,sha256,sha1,crc32,data,updated_at) VALUES($1,$2,$3,$4,$5,$6,$7,$8,now()) ON CONFLICT(id) DO UPDATE SET relative_path=excluded.relative_path,size=excluded.size,sha256=COALESCE(excluded.sha256,artifacts.sha256),sha1=COALESCE(excluded.sha1,artifacts.sha1),crc32=COALESCE(excluded.crc32,artifacts.crc32),data=excluded.data,updated_at=now()", connection, transaction);
        Add(command, artifact.Id, artifact.LibraryId, artifact.RelativePath, artifact.Size, DbValue(hash), DbValue(content?.Sha1), DbValue(content?.Crc32), Json(artifact));
        await command.ExecuteNonQueryAsync(ct);
        foreach (var item in evidence)
        {
            await using var ev = new NpgsqlCommand("INSERT INTO artifact_evidence(artifact_id,data) SELECT $1,$2 WHERE NOT EXISTS (SELECT 1 FROM artifact_evidence WHERE artifact_id=$1 AND data->>'kind'=$3 AND data->>'value'=$4 AND data->>'source'=$5 AND data->>'sourceVersion'=$6)", connection, transaction);
            Add(ev, artifact.Id, Json(item), item.Kind, item.Value, item.Source, item.SourceVersion); await ev.ExecuteNonQueryAsync(ct);
        }
        if (artifact.State == ArtifactState.Ignored)
        {
            await using var resolve = new NpgsqlCommand("""
                UPDATE review_items SET state='Resolved',
                    data=jsonb_set(jsonb_set(data,'{state}',to_jsonb(2)),'{resolution}','"Ignored non-game content"'::jsonb),
                    updated_at=now()
                WHERE state<>'Resolved' AND data->>'reason'='Unknown content'
                  AND data->>'payloadJson' ILIKE '%' || $1::text || '%'
                """, connection, transaction);
            Add(resolve, artifact.Id);
            await resolve.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    public Task<Artifact?> FindByPathAsync(Guid libraryId, string relativePath, CancellationToken ct) => SingleJsonAsync<Artifact>("SELECT data FROM artifacts WHERE library_id=$1 AND relative_path=$2", ct, libraryId, relativePath);
    public Task<ArtifactOverride?> GetArtifactOverrideAsync(Guid artifactId, CancellationToken ct) =>
        SingleJsonAsync<ArtifactOverride>("SELECT data FROM artifact_overrides WHERE artifact_id=$1", ct, artifactId);
    public async Task MarkArtifactIgnoredAsync(Guid artifactId, long nextVersion, Evidence evidence, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var update = new NpgsqlCommand("""
            UPDATE artifacts SET data=jsonb_set(jsonb_set(jsonb_set(jsonb_set(jsonb_set(data,
                '{state}','3'::jsonb),'{mediaType}','6'::jsonb),'{confidence}','4'::jsonb),'{platform}','null'::jsonb),
                '{version}',to_jsonb($2::bigint)),updated_at=now() WHERE id=$1
            """, connection, transaction))
        { Add(update, artifactId, nextVersion); await update.ExecuteNonQueryAsync(ct); }
        await using (var ev = new NpgsqlCommand("INSERT INTO artifact_evidence(artifact_id,data) SELECT $1,$2 WHERE NOT EXISTS (SELECT 1 FROM artifact_evidence WHERE artifact_id=$1 AND data->>'kind'=$3 AND data->>'value'=$4 AND data->>'source'=$5 AND data->>'sourceVersion'=$6)", connection, transaction))
        { Add(ev, artifactId, Json(evidence), evidence.Kind, evidence.Value, evidence.Source, evidence.SourceVersion); await ev.ExecuteNonQueryAsync(ct); }
        await using (var resolve = new NpgsqlCommand("""
            UPDATE review_items SET state='Resolved',
                data=jsonb_set(jsonb_set(data,'{state}',to_jsonb(2)),'{resolution}','"Ignored non-game content"'::jsonb),updated_at=now()
            WHERE state<>'Resolved' AND data->>'reason'='Unknown content' AND data->>'payloadJson' ILIKE '%' || $1::text || '%'
            """, connection, transaction))
        { Add(resolve, artifactId); await resolve.ExecuteNonQueryAsync(ct); }
        await transaction.CommitAsync(ct);
    }
    public Task<Artifact?> FindByHashAsync(Guid libraryId, long size, string sha256, CancellationToken ct) => SingleJsonAsync<Artifact>("SELECT data FROM artifacts WHERE library_id=$1 AND size=$2 AND sha256=$3 LIMIT 1", ct, libraryId, size, sha256);
    private const string UnhashedArtifacts = "FROM artifacts a JOIN library_roots l ON l.id=a.library_id WHERE a.sha256 IS NULL AND a.data->>'state'='0' AND l.data->>'enabled'='true'";
    public Task<IReadOnlyList<Artifact>> ListUnhashedArtifactsAsync(Guid after, int limit, CancellationToken ct) =>
        ListJsonAsync<Artifact>($"SELECT a.data {UnhashedArtifacts} AND a.id>$1 ORDER BY a.id LIMIT $2", ct, after, Math.Clamp(limit, 1, 1000));
    public async Task<RetentionResult> ApplyRetentionAsync(DateTimeOffset reviewCutoff, DateTimeOffset auditCutoff, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        async Task<long> DeleteAsync(string sql, params object[] values)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            Add(command, values);
            return await command.ExecuteNonQueryAsync(ct);
        }
        // Only questions the system answered go; an operator's answer is a decision the next scan
        // must keep finding, or it would ask the same question again.
        var reviews = await DeleteAsync("DELETE FROM review_items WHERE state='Resolved' AND data->>'resolution' LIKE 'system:%' " +
            "AND coalesce((data->>'resolvedAt')::timestamptz, updated_at) < $1", reviewCutoff);
        var resolutions = await DeleteAsync("DELETE FROM resolutions WHERE created_at < $1", reviewCutoff);
        var operations = await DeleteAsync("DELETE FROM review_operations WHERE created_at < $1", reviewCutoff);
        var audit = await DeleteAsync("DELETE FROM audit_events WHERE created_at < $1 AND NOT (coalesce(data->>'action','') = ANY($2))",
            auditCutoff, RetentionPolicy.ProtectedAuditActions.ToArray());
        var result = new RetentionResult(reviews, resolutions, operations, audit);
        await using (var record = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction))
        {
            var now = DateTimeOffset.UtcNow;
            var id = Guid.NewGuid();
            Add(record, id, Json(new AuditEvent(id, ReviewIdentity.SystemActor, "RetentionApplied", "System", Guid.Empty,
                Json(new { reviewCutoff, auditCutoff }), Json(result), Guid.NewGuid(), now)), now);
            await record.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return result;
    }
    public async Task<(long Count, long Bytes)> CountUnhashedArtifactsAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand($"SELECT count(*), COALESCE(sum(a.size),0)::bigint {UnhashedArtifacts}");
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }
    public async Task<long> MarkMissingExceptAsync(Guid libraryId, IReadOnlySet<string> paths, DateTimeOffset at, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var missing = new List<Guid>();
        await using (var command = new NpgsqlCommand("""
            UPDATE artifacts SET
                data=jsonb_set(jsonb_set(jsonb_set(data,'{state}',to_jsonb(1)),'{lastSeenAt}',to_jsonb($3::timestamptz)),'{version}',to_jsonb(coalesce((data->>'version')::bigint,0)+1)),
                updated_at=now()
            -- The state is stored as the enum's ordinal, as every other query here reads it:
            -- 0 is Present and 1 is Missing. Comparing against the name matched no row, so a file
            -- deleted from the archive stayed Present and kept its Play control.
            WHERE library_id=$1 AND data->>'state'='0' AND NOT(relative_path=ANY($2))
            RETURNING id
            """, connection, transaction))
        {
            Add(command, libraryId, paths.ToArray(), at);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) missing.Add(reader.GetGuid(0));
        }
        // An unknown-content question about a file that is no longer there has no answer to give.
        if (missing.Count > 0)
            await ResolveSystemReviewsAsync(connection, transaction,
                missing.Select(ReviewIdentity.UnknownContent).ToArray(), ReviewIdentity.SystemMissing, "Unknown content", ct);
        await transaction.CommitAsync(ct);
        return missing.Count;
    }

    public async Task<Page<Artifact>> SearchArtifactsAsync(string? query, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page); pageSize = Math.Clamp(pageSize, 1, 200);
        var where = string.IsNullOrWhiteSpace(query) ? "" : " WHERE relative_path ILIKE $1";
        await using var count = dataSource.CreateCommand("SELECT count(*) FROM artifacts" + where);
        if (where.Length > 0) count.Parameters.AddWithValue($"%{query}%");
        var total = Convert.ToInt64(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await using var cmd = dataSource.CreateCommand("SELECT data FROM artifacts" + where + $" ORDER BY relative_path LIMIT {pageSize} OFFSET {(page - 1) * pageSize}");
        if (where.Length > 0) cmd.Parameters.AddWithValue($"%{query}%");
        var items = await ReadAsync<Artifact>(cmd, ct);
        return new(items, page, pageSize, total);
    }

    public async Task<ArtifactDetails?> GetArtifactDetailsAsync(Guid id, CancellationToken ct)
    {
        var artifact = await SingleJsonAsync<Artifact>("SELECT data FROM artifacts WHERE id=$1", id, ct);
        if (artifact is null) return null;
        var library = await GetLibraryAsync(artifact.LibraryId, ct) ?? throw new InvalidDataException("Artifact library is missing.");
        var evidence = await ListJsonAsync<Evidence>("SELECT data FROM artifact_evidence WHERE artifact_id=$1 ORDER BY created_at", ct, id);
        var members = await ListArchiveMembersAsync(id, ct);
        var bundles = await ListJsonAsync<Bundle>("SELECT data FROM bundles WHERE data->'members' @> $1::jsonb ORDER BY updated_at DESC", ct, Json(new[] { new { artifactId = id } }));
        var findings = await ListJsonAsync<Finding>("SELECT data FROM findings WHERE data->>'artifactId'=$1 ORDER BY created_at DESC", ct, id.ToString());
        var duplicates = artifact.Sha256 is null ? [] : await ListJsonAsync<Artifact>("SELECT data FROM artifacts WHERE size=$1 AND sha256=$2 AND id<>$3 ORDER BY relative_path", ct, artifact.Size, artifact.Sha256, id);
        // A shared blob's database id is canonical, including records written before a deduplicated
        // upsert preserved that id in the JSON document. Never attach a hash for a different size.
        var content = artifact.ContentBlobId is Guid blobId
            ? await SingleJsonAsync<ContentBlob>("SELECT jsonb_set(data,'{id}',to_jsonb(id)) FROM content_blobs WHERE id=$1 AND size=$2 AND ($3::text IS NULL OR sha256=$3)", ct, blobId, artifact.Size, DbValue(artifact.Sha256))
            : null;
        return new(artifact, library, evidence, members, bundles, findings, duplicates, content);
    }

    public async Task<DashboardSummary> GetDashboardSummaryAsync(CancellationToken ct)
    {
        // One pass per table: the artifact, scan, review and game counters used to be separate scalar
        // subqueries, each scanning the same table again. FILTER keeps every counter's predicate exactly
        // as it was, so the numbers are unchanged; only the number of scans drops.
        var visible = CatalogVisibility.SqlPredicate("g");
        var sql = $$$"""
        WITH artifact_counts AS (
          SELECT count(*) AS total,
            count(*) FILTER (WHERE data->>'state'='0') AS present,
            coalesce(sum(size) FILTER (WHERE data->>'state'='0'),0) AS present_bytes,
            count(*) FILTER (WHERE data->>'state'='0' AND sha256 IS NOT NULL) AS hashed,
            count(*) FILTER (WHERE data->>'state'='0' AND data->>'mediaType'<>'7') AS recognized,
            count(*) FILTER (WHERE data->>'state'='0' AND data->>'mediaType'='7') AS unknown,
            count(*) FILTER (WHERE data->>'state'='1') AS missing
          FROM artifacts
        ), duplicate_counts AS (
          SELECT coalesce(sum(c-1),0) AS duplicates,coalesce(sum((c-1)*size),0) AS duplicate_bytes
          FROM (SELECT size,count(*) c FROM artifacts WHERE sha256 IS NOT NULL AND data->>'state'='0' GROUP BY size,sha256 HAVING count(*)>1) d
        ), scan_counts AS (
          SELECT count(*) FILTER (WHERE data->>'state' NOT IN ('6','7','8')) AS active,
            count(*) FILTER (WHERE data->>'state'='6') AS completed,
            max((data->>'finishedAt')::timestamptz) FILTER (WHERE data->>'state'='6' AND data->>'mode' IN ('1','2')) AS last_full,
            max((data->>'finishedAt')::timestamptz) FILTER (WHERE data->>'state'='6' AND data->>'mode'='0') AS last_incremental
          FROM scan_runs
        ), review_counts AS (
          SELECT count(*) FILTER (WHERE data->>'reason'<>'Unknown content') AS actionable,count(*) AS records
          FROM review_items WHERE state='Open'
        ), game_counts AS (
          SELECT count(DISTINCT lower(g.title)) FILTER (WHERE {{{visible}}}) AS visible,
            count(DISTINCT lower(g.title)) FILTER (WHERE NOT ({{{visible}}})) AS excluded
          FROM games g
        )
        SELECT
          (SELECT count(*) FROM library_roots), a.total, a.present, gc.visible,
          (SELECT count(DISTINCT lower(g.data->>'title') || ':' || coalesce(r.data->>'platform',''))
             FROM releases r JOIN games g ON g.id=r.game_id WHERE {{{visible}}}),
          (SELECT count(*) FROM bundles),
          a.present_bytes, a.hashed, a.recognized, a.unknown - ({{{BundledUnknownArtifactsSql}}}), a.missing,
          d.duplicates, d.duplicate_bytes,
          rc.actionable,
          (SELECT count(*) FROM findings WHERE data->>'severity'='3'),
          s.active,
          (SELECT count(*) FROM library_roots l WHERE coalesce((l.data->>'enabled')::boolean,true)=true AND
             (coalesce((l.data->>'isAvailable')::boolean,false)=false OR coalesce((l.data->>'isReadOnly')::boolean,false)=false OR
              (coalesce((l.data->>'hasEntries')::boolean,true)=false AND EXISTS (SELECT 1 FROM artifacts x WHERE x.library_id=l.id AND x.data->>'state'='0')))),
          gc.excluded,
          (SELECT count(*) FROM match_candidates WHERE state NOT IN ('Accepted','Rejected')),
          s.last_full, s.last_incremental,
          ((SELECT count(*) FROM catalog_sources) > 0 AND s.completed = 0),
          rc.records,
          (SELECT count(*) FROM (
             SELECT DISTINCT game_id,coalesce(data->>'platform','')
             FROM game_artwork
             WHERE {{{ArtworkNeedsReviewPredicate}}}
           ) artwork_review)
        FROM artifact_counts a, duplicate_counts d, scan_counts s, review_counts rc, game_counts gc
        """;
        await using var command = dataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(ct); await reader.ReadAsync(ct);
        return new(reader.GetInt64(0),
            reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5),
            reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9), reader.GetInt64(10),
            reader.GetInt64(11), reader.GetInt64(12), reader.GetInt64(13), reader.GetInt64(14), reader.GetInt64(15), reader.GetInt64(16),
            reader.GetInt64(17), reader.GetInt64(18), reader.IsDBNull(19) ? null : reader.GetFieldValue<DateTimeOffset>(19),
            reader.IsDBNull(20) ? null : reader.GetFieldValue<DateTimeOffset>(20), reader.GetBoolean(21),
            reader.GetInt64(22), reader.GetInt64(23));
    }

    public async Task<PlayabilitySummary> GetPlayabilitySummaryAsync(CancellationToken ct)
    {
        var supportedPlatforms = PlayableFormats.Pairs.Select(pair => pair.Split('|', 2)[0])
            .Distinct(StringComparer.Ordinal).Order().ToArray();
        var playablePairs = PlayableFormats.Pairs.ToArray();
        var visible = CatalogVisibility.SqlPredicate("g");
        var common = $$$"""
            WITH visible_games AS (
              SELECT DISTINCT ON (lower(g.title)) g.id
              FROM games g
              WHERE {{{visible}}}
              ORDER BY lower(g.title),g.updated_at DESC
            ), game_platforms AS (
              SELECT DISTINCT vg.id,lower(coalesce(r.data->>'platform','')) AS platform
              FROM visible_games vg
              LEFT JOIN releases r ON r.game_id=vg.id
            ), game_states AS (
              SELECT vg.id,
                coalesce(bool_or(gp.platform=ANY($1)),false) AS supported,
                EXISTS (
                  SELECT 1 FROM game_artifact_links x
                  JOIN artifacts a ON a.id=x.artifact_id
                  WHERE x.game_id=vg.id AND a.data->>'state'='0'
                    AND lower(coalesce(a.data->>'platform','')) || '|' ||
                        lower(coalesce(substring(a.relative_path from '\.[^./\\]+$'),'')) = ANY($2)
                ) OR {{{HasSheetBesideTrackSql("vg.id", "$2")}}} AS ready
              FROM visible_games vg LEFT JOIN game_platforms gp ON gp.id=vg.id
              GROUP BY vg.id
            )
            """;
        await using var totalCommand = dataSource.CreateCommand(common + """
            SELECT count(*) FILTER (WHERE supported),
                   count(*) FILTER (WHERE supported AND ready),
                   count(*) FILTER (WHERE NOT supported)
            FROM game_states
            """);
        Add(totalCommand, supportedPlatforms, playablePairs);
        long supported; long ready; long unsupported;
        await using (var reader = await totalCommand.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            supported = reader.GetInt64(0);
            ready = reader.GetInt64(1);
            unsupported = reader.GetInt64(2);
        }

        await using var platformCommand = dataSource.CreateCommand(common + """
            SELECT gp.platform,count(DISTINCT gp.id),
                   count(DISTINCT gp.id) FILTER (WHERE gs.ready)
            FROM game_platforms gp JOIN game_states gs ON gs.id=gp.id
            WHERE gp.platform=ANY($1)
            GROUP BY gp.platform ORDER BY gp.platform
            """);
        Add(platformCommand, supportedPlatforms, playablePairs);
        var byPlatform = new List<PlatformPlayabilitySummary>();
        await using (var reader = await platformCommand.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var platformSupported = reader.GetInt64(1);
                var platformReady = reader.GetInt64(2);
                byPlatform.Add(new(reader.GetString(0), platformSupported, platformReady,
                    platformSupported - platformReady));
            }
        return new(supported, ready, supported - ready, unsupported, byPlatform);
    }

    public async Task<StorageSummary> GetStorageSummaryAsync(CancellationToken ct)
    {
        // Storage needs only the two byte totals; computing the full dashboard here doubled its cost
        // for every storage poll. Both expressions are the dashboard's own, so the values agree.
        long totalBytes; long duplicateBytes;
        await using (var totals = dataSource.CreateCommand("""
            SELECT (SELECT coalesce(sum(size),0) FROM artifacts WHERE data->>'state'='0'),
              (SELECT coalesce(sum((c-1)*size),0) FROM (SELECT size,count(*) c FROM artifacts WHERE sha256 IS NOT NULL AND data->>'state'='0' GROUP BY size,sha256 HAVING count(*)>1) d)
            """))
        await using (var totalsReader = await totals.ExecuteReaderAsync(ct))
        {
            await totalsReader.ReadAsync(ct);
            totalBytes = totalsReader.GetInt64(0); duplicateBytes = totalsReader.GetInt64(1);
        }
        var platforms = await ListPlatformsAsync(ct);
        const string sql = "SELECT l.id,l.name,count(a.id)::bigint,coalesce(sum(a.size) FILTER (WHERE a.data->>'state'='0'),0)::bigint,count(a.id) FILTER (WHERE a.data->>'state'='1')::bigint FROM library_roots l LEFT JOIN artifacts a ON a.library_id=l.id GROUP BY l.id,l.name ORDER BY l.name";
        await using var command = dataSource.CreateCommand(sql); var libraries = new List<LibraryStorageSummary>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) libraries.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4)));
        return new(totalBytes, duplicateBytes, platforms, libraries);
    }

    /// <summary>
    /// Present files of an unknown type that a bundle's own question already covers, such as the data of
    /// an extracted title. Nobody is waiting for an answer about them, so they are not reported as unidentified.
    /// </summary>
    private const string BundledUnknownArtifactsSql = """
        SELECT count(DISTINCT a.id) FROM bundles b
        CROSS JOIN LATERAL jsonb_array_elements(b.data->'members') m
        JOIN artifacts a ON a.id=(m->>'artifactId')::uuid
        WHERE a.data->>'state'='0' AND a.data->>'mediaType'='7'
        """;

    public async Task<HealthSummary> GetHealthSummaryAsync(CancellationToken ct)
    {
        var sql = $$$"""
            SELECT
              (SELECT count(*) FROM findings WHERE data->>'severity'='3'),
              (SELECT count(*) FROM findings WHERE data->>'severity'='2'),
              (SELECT count(*) FROM findings WHERE data->>'severity' IN ('0','1')),
              (SELECT count(*) FROM artifacts WHERE data->>'state'='0' AND data->>'mediaType'='7') - ({{{BundledUnknownArtifactsSql}}}),
              (SELECT count(*) FROM artifacts WHERE data->>'state'='1'),
              (SELECT count(*) FROM bundles WHERE data->>'state' IN ('1','2'))
            """;
        await using var command = dataSource.CreateCommand(sql);
        long critical; long warning; long notice; long unknown; long missing; long incomplete;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            critical = reader.GetInt64(0); warning = reader.GetInt64(1); notice = reader.GetInt64(2);
            unknown = reader.GetInt64(3); missing = reader.GetInt64(4); incomplete = reader.GetInt64(5);
        }
        var recent = await ListJsonAsync<Finding>(
            "SELECT data FROM findings ORDER BY created_at DESC LIMIT 100", ct);
        return new(critical, warning, notice, unknown, missing, incomplete, recent);
    }

    public async Task<SystemMetricsCounts> GetSystemMetricsCountsAsync(CancellationToken ct)
    {
        // The metrics endpoint used to load and deserialize up to 200 jobs, 100 scans, 500 review groups
        // and 1000 artwork rows only to count them. Each CTE keeps the window and ordering of the list it
        // replaces (ListJobsAsync, ListScansAsync, ListReviewGroupsAsync, ListArtworkNeedingReviewAsync),
        // and the review grouping mirrors SearchReviewGroupsAsync, so the counters are unchanged.
        var sql = $"""
            WITH recent_jobs AS (
              SELECT data FROM jobs WHERE data IS NOT NULL ORDER BY scheduled_at DESC LIMIT 200
            ), recent_scans AS (
              SELECT data FROM scan_runs ORDER BY created_at DESC LIMIT 100
            ), review_source AS (
              SELECT ri.id,ri.data,ri.updated_at,a.size,l.name AS library,a.data->>'platform' AS platform,
                CASE
                    WHEN ri.data->>'reason' ILIKE '%unknown%' THEN 'unknown'
                    WHEN ri.data->>'reason' ILIKE '%incomplete%' THEN 'incomplete'
                    WHEN ri.data->>'reason' ILIKE '%integrity%' OR ri.data->>'reason' ILIKE '%changed%' THEN 'changed'
                    WHEN ri.data->>'reason' ILIKE '%duplicate%' THEN 'duplicates'
                    ELSE 'decisions'
                END AS category,
                {TitlePathPatternSql} AS path_pattern
              FROM review_items ri
              LEFT JOIN artifacts a ON a.id=coalesce(
                  nullif((ri.data->>'payloadJson')::jsonb->>'id',''),
                  nullif((ri.data->>'payloadJson')::jsonb->>'Id',''))::uuid
              LEFT JOIN library_roots l ON l.id=a.library_id
              WHERE ri.state='Open' {EnabledLibrarySql}
            ), review_ranked AS (
              SELECT review_source.*,row_number() OVER (
                  PARTITION BY category,data->>'reason',library,platform,path_pattern ORDER BY updated_at DESC,id) AS scope_rank
              FROM review_source
            ), review_groups AS (
              SELECT max((data->>'severity')::int) AS severity_rank,least(count(*),10000)::bigint AS scoped_count,
                coalesce(sum(size) FILTER (WHERE scope_rank <= 10000),0)::bigint AS estimated_bytes,
                max(updated_at) AS latest_updated_at
              FROM review_ranked
              GROUP BY category,data->>'reason',library,platform,path_pattern
              ORDER BY severity_rank DESC,estimated_bytes DESC,scoped_count DESC,latest_updated_at DESC
              LIMIT 500
            ), artwork AS (
              SELECT data FROM (
                SELECT DISTINCT ON (game_id,coalesce(data->>'platform','')) game_id,coalesce(data->>'platform','') AS platform_key,data
                FROM game_artwork WHERE {ArtworkNeedsReviewPredicate}
                ORDER BY game_id,coalesce(data->>'platform',''),quality_score,updated_at DESC) review
              ORDER BY game_id,platform_key
              LIMIT 1000
            )
            SELECT j.queued,j.active,j.failed,j.total,s.active,s.failed,s.completed,s.rate,
              r.groups,r.items,r.bytes,w.items,w.quality
            FROM (SELECT count(*) FILTER (WHERE data->>'state'='0')::int AS queued,
                    count(*) FILTER (WHERE data->>'state'='1')::int AS active,
                    count(*) FILTER (WHERE data->>'state' IN ('4','5'))::int AS failed,
                    count(*)::int AS total
                  FROM recent_jobs) j,
                 (SELECT count(*) FILTER (WHERE data->>'state' IN ('1','2','3'))::int AS active,
                    count(*) FILTER (WHERE data->>'state'='7')::int AS failed,
                    count(*) FILTER (WHERE completed)::int AS completed,
                    avg((data->>'itemsCompleted')::double precision / greatest(1,
                        extract(epoch FROM (data->>'finishedAt')::timestamptz - (data->>'startedAt')::timestamptz)::double precision))
                      FILTER (WHERE completed) AS rate
                  FROM (SELECT data,data->>'state'='6' AND data->>'startedAt' IS NOT NULL AND data->>'finishedAt' IS NOT NULL AS completed
                        FROM recent_scans) scans) s,
                 (SELECT count(*)::int AS groups,coalesce(sum(scoped_count),0)::bigint AS items,
                    coalesce(sum(estimated_bytes),0)::bigint AS bytes
                  FROM review_groups) r,
                 (SELECT count(*)::int AS items,coalesce(sum((data->>'qualityScore')::numeric),0) AS quality
                  FROM artwork) w
            """;
        await using var command = dataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var completedScans = reader.GetInt32(6);
        var artworkItems = reader.GetInt32(11);
        // Averages are rounded here, as the list-based version did, so the JSON values stay identical.
        return new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3),
            reader.GetInt32(4), reader.GetInt32(5),
            completedScans == 0 ? 0 : Math.Round(reader.GetDouble(7), 2),
            reader.GetInt32(8), reader.GetInt64(9), reader.GetInt64(10), artworkItems,
            artworkItems == 0 ? 100 : Math.Round(reader.GetDecimal(12) / artworkItems, 2));
    }

    public Task<IReadOnlyList<Artifact>> GetDuplicatesAsync(CancellationToken ct) => ListJsonAsync<Artifact>("SELECT data FROM artifacts WHERE (size,sha256) IN (SELECT size,sha256 FROM artifacts WHERE sha256 IS NOT NULL GROUP BY size,sha256 HAVING count(*)>1) ORDER BY sha256,relative_path", ct);

    public async Task ReplaceArchiveMembersAsync(Guid artifactId, IReadOnlyList<ArchiveMember> members, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var delete = new NpgsqlCommand("DELETE FROM archive_members WHERE artifact_id=$1", connection, transaction))
        {
            Add(delete, artifactId);
            await delete.ExecuteNonQueryAsync(ct);
        }
        foreach (var member in members)
        {
            await using var insert = new NpgsqlCommand("INSERT INTO archive_members(id,artifact_id,sequence,path,data) VALUES($1,$2,$3,$4,$5)", connection, transaction);
            Add(insert, member.Id, artifactId, member.Sequence, member.Path, Json(member));
            await insert.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    public Task<IReadOnlyList<ArchiveMember>> ListArchiveMembersAsync(Guid artifactId, CancellationToken ct) =>
        ListJsonAsync<ArchiveMember>("SELECT data FROM archive_members WHERE artifact_id=$1 ORDER BY sequence", ct, artifactId);
    public async Task AddBundleAsync(Bundle bundle, CancellationToken ct) => await ExecuteAsync("INSERT INTO bundles(id,data) VALUES($1,$2) ON CONFLICT(id) DO UPDATE SET data=excluded.data,updated_at=now()", ct, bundle.Id, Json(bundle));
    public Task<IReadOnlyList<Bundle>> ListBundlesAsync(CancellationToken ct) => ListJsonAsync<Bundle>("SELECT data FROM bundles ORDER BY updated_at DESC", ct);
    public async Task AddReviewAsync(ReviewItem item, CancellationToken ct)
    {
        // A review the system closed because its condition went away is reopened when the condition
        // returns; anything an operator resolved stays resolved. The reopening is audited. "existing"
        // reads the pre-statement snapshot and must not lock the row the upsert itself modifies.
        var auditId = Guid.NewGuid();
        await using var command = dataSource.CreateCommand("""
            WITH existing AS (SELECT id,data FROM review_items WHERE id=$1),
            upserted AS (
                INSERT INTO review_items(id,state,data) VALUES($1,$2,$3)
                ON CONFLICT(id) DO UPDATE SET state=excluded.state,
                    data=jsonb_set(excluded.data,'{createdAt}',review_items.data->'createdAt'),updated_at=now()
                WHERE excluded.state='Open' AND review_items.state='Resolved'
                  AND starts_with(coalesce(review_items.data->>'resolution',''),$4)
                RETURNING id,data)
            INSERT INTO audit_events(id,data,created_at)
            SELECT $5::uuid,jsonb_build_object('id',$5::uuid,'actor',$6::text,'action','ReviewReopenedBySystem',
                'targetType','ReviewItem','targetId',u.id,'beforeJson',e.data::text,'afterJson',u.data::text,
                'correlationId',$5::uuid,'createdAt',now()),now()
            FROM upserted u JOIN existing e ON e.id=u.id
            """);
        Add(command, item.Id, item.State.ToString(), Json(item), ReviewIdentity.SystemResolutionPrefix, auditId, ReviewIdentity.SystemActor);
        await command.ExecuteNonQueryAsync(ct);
        if (item.State != ReviewState.Open) return;
        // An open question stays current: a later scan can find more than the first one did. This only
        // updates what the question describes, so it is no decision and is not audited.
        await using var refresh = dataSource.CreateCommand("""
            UPDATE review_items SET data=jsonb_set(data,'{payloadJson}',to_jsonb($2::text)),updated_at=now()
            WHERE id=$1 AND state='Open' AND data->>'payloadJson' IS DISTINCT FROM $2::text
            """);
        refresh.Parameters.AddWithValue(item.Id);
        // A JSON-shaped string would otherwise be sent as jsonb, while this column value is text.
        refresh.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, item.PayloadJson);
        await refresh.ExecuteNonQueryAsync(ct);
    }
    public async Task<bool> ResolveSystemReviewAsync(Guid reviewId, string resolution, CancellationToken ct)
    {
        if (!resolution.StartsWith(ReviewIdentity.SystemResolutionPrefix, StringComparison.Ordinal))
            throw new ArgumentException("Automatic resolutions must carry the system provenance prefix.", nameof(resolution));
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var resolved = await ResolveSystemReviewsAsync(connection, transaction, [reviewId], resolution, null, ct);
        await transaction.CommitAsync(ct);
        return resolved > 0;
    }
    /// <summary>
    /// Resolve the open reviews among <paramref name="reviewIds"/>, recording the system provenance and
    /// one audit event per review. Deferred and resolved reviews belong to the operator and are skipped.
    /// </summary>
    private static async Task<int> ResolveSystemReviewsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid[] reviewIds, string resolution, string? reason, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            WITH before AS (
                SELECT id,data FROM review_items
                WHERE id=ANY($1) AND state='Open' AND ($3::text IS NULL OR data->>'reason'=$3)
                FOR UPDATE),
            resolved AS (
                UPDATE review_items r SET state='Resolved',
                    data=r.data || jsonb_build_object('state',2,'resolution',$2::text,'resolvedAt',now()),
                    updated_at=now()
                FROM before b WHERE r.id=b.id
                RETURNING r.id,r.data,b.data AS before_data),
            audited AS (SELECT gen_random_uuid() AS audit_id,* FROM resolved)
            INSERT INTO audit_events(id,data,created_at)
            SELECT audit_id,jsonb_build_object('id',audit_id,'actor',$4::text,'action','ReviewResolvedBySystem',
                'targetType','ReviewItem','targetId',id,'beforeJson',before_data::text,'afterJson',data::text,
                'correlationId',audit_id,'createdAt',now()),now()
            FROM audited
            """, connection, transaction);
        command.Parameters.AddWithValue(reviewIds);
        command.Parameters.Add(new NpgsqlParameter { Value = resolution, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = DbValue(reason), NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = ReviewIdentity.SystemActor, NpgsqlDbType = NpgsqlDbType.Text });
        return await command.ExecuteNonQueryAsync(ct);
    }
    public Task<IReadOnlyList<ReviewItem>> ListReviewsAsync(CancellationToken ct) => ListJsonAsync<ReviewItem>("SELECT data FROM review_items ORDER BY updated_at DESC", ct);
    public async Task<Page<ReviewItem>> SearchReviewsAsync(ReviewState? state, string? reason, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page); pageSize = Math.Clamp(pageSize, 1, 200); var clauses = new List<string>(); var values = new List<object>();
        if (state is not null) { clauses.Add($"state=${values.Count + 1}"); values.Add(state.ToString()!); }
        if (!string.IsNullOrWhiteSpace(reason)) { clauses.Add($"data->>'reason'=${values.Count + 1}"); values.Add(reason); }
        var where = clauses.Count == 0 ? "" : " WHERE " + string.Join(" AND ", clauses);
        await using var count = dataSource.CreateCommand("SELECT count(*) FROM review_items" + where); Add(count, values.ToArray());
        var total = Convert.ToInt64(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await using var command = dataSource.CreateCommand("SELECT data FROM review_items" + where + $" ORDER BY updated_at DESC LIMIT {pageSize} OFFSET {(page - 1) * pageSize}"); Add(command, values.ToArray());
        return new(await ReadAsync<ReviewItem>(command, ct), page, pageSize, total);
    }
    public async Task<IReadOnlyList<ReviewGroup>> ListReviewGroupsAsync(ReviewState state, CancellationToken ct) =>
        (await SearchReviewGroupsAsync(new ReviewGroupQuery { State = state, Page = 1, PageSize = 500 }, ct)).Items;

    // The title folder the scan groups games by: roms/<platform>/<title>/*, PC/<title>/*, <release>/*.
    private const string TitlePathPatternSql = """
        CASE
            WHEN a.relative_path IS NULL THEN '(no file path)'
            WHEN lower(split_part(a.relative_path, '/', 1))='roms' AND array_length(string_to_array(a.relative_path, '/'), 1) >= 4
                THEN split_part(a.relative_path, '/', 1) || '/' || split_part(a.relative_path, '/', 2) || '/' || split_part(a.relative_path, '/', 3) || '/*'
            WHEN array_length(string_to_array(a.relative_path, '/'), 1) >= 3
                THEN split_part(a.relative_path, '/', 1) || '/' || split_part(a.relative_path, '/', 2) || '/*'
            WHEN position('/' in a.relative_path) > 0 THEN split_part(a.relative_path, '/', 1) || '/*'
            ELSE a.relative_path
        END
        """;

    private const string FolderPathPatternSql = """
        CASE
            WHEN a.relative_path IS NULL THEN '(no file path)'
            WHEN position('/' in a.relative_path) > 0 THEN regexp_replace(a.relative_path, '/[^/]*$', '') || '/*'
            ELSE a.relative_path
        END
        """;

    // Reviews without a file (bundle and decision reviews) always count; file reviews only in enabled libraries.
    private const string EnabledLibrarySql = "AND (l.id IS NULL OR l.data->>'enabled'='true')";

    public async Task<ReviewGroupPreview> PreviewReviewGroupAsync(IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        if (ids.Count is 0 or > 10000) throw new ArgumentException("A preview covers between 1 and 10,000 reviews.", nameof(ids));
        await using var command = dataSource.CreateCommand("""
            WITH chosen AS (
                SELECT ri.id, ri.state, a.id AS artifact_id, a.size, a.relative_path, l.name AS library, a.data->>'platform' AS platform
                FROM review_items ri
                LEFT JOIN artifacts a ON a.id=coalesce(
                    nullif((ri.data->>'payloadJson')::jsonb->>'id',''),
                    nullif((ri.data->>'payloadJson')::jsonb->>'Id',''))::uuid
                LEFT JOIN library_roots l ON l.id=a.library_id
                WHERE ri.id = ANY($1))
            SELECT count(*)::int, count(DISTINCT artifact_id)::int,
                (SELECT coalesce(sum(size),0)::bigint FROM (SELECT DISTINCT artifact_id, size FROM chosen WHERE artifact_id IS NOT NULL) files),
                coalesce(array_agg(DISTINCT library) FILTER (WHERE library IS NOT NULL), '{}'),
                coalesce(array_agg(DISTINCT platform) FILTER (WHERE platform IS NOT NULL), '{}'),
                coalesce((array_agg(relative_path ORDER BY relative_path) FILTER (WHERE relative_path IS NOT NULL))[1:10], '{}'),
                count(*) FILTER (WHERE state='Resolved')::int
            FROM chosen
            """);
        command.Parameters.AddWithValue(ids.ToArray());
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt64(2), reader.GetFieldValue<string[]>(3),
            reader.GetFieldValue<string[]>(4), reader.GetFieldValue<string[]>(5), reader.GetInt32(6));
    }

    public async Task<IReadOnlyList<ReviewOperationSummary>> ListReviewOperationsAsync(int limit, CancellationToken ct) =>
        (await ListJsonAsync<ReviewOperation>("SELECT data FROM review_operations ORDER BY created_at DESC LIMIT $1", ct, Math.Clamp(limit, 1, 100)))
            .Select(operation => new ReviewOperationSummary(operation.Id, operation.Resolution, operation.Actor, operation.CreatedAt,
                operation.UndoneAt, operation.BulkAction, operation.ScopePattern, operation.Before.Count))
            .ToArray();

    public async Task<Page<ReviewGroup>> SearchReviewGroupsAsync(ReviewGroupQuery query,
        CancellationToken ct)
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 500);
        var filters = new List<string>();
        var values = new List<object> { query.State.ToString(), pageSize, (page - 1) * pageSize };
        void Filter(string clause, object value)
        {
            values.Add(value);
            filters.Add(string.Format(CultureInfo.InvariantCulture, clause, values.Count));
        }
        if (query.Category?.Equals("actionable", StringComparison.OrdinalIgnoreCase) == true)
            filters.Add("category NOT IN ('unknown','duplicates')");
        else if (!string.IsNullOrWhiteSpace(query.Category))
            Filter("category=${0}", query.Category.Trim().ToLowerInvariant());
        if (!string.IsNullOrWhiteSpace(query.Search)) Filter("concat_ws(' ',reason,path_pattern,recommended_action,library,platform) ILIKE ${0}", $"%{query.Search.Trim()}%");
        if (!string.IsNullOrWhiteSpace(query.Library)) Filter("library=${0}", query.Library.Trim());
        if (!string.IsNullOrWhiteSpace(query.Platform)) Filter("platform=${0}", query.Platform.Trim());
        if (query.Severity is not null) Filter("severity_rank=${0}", (int)query.Severity.Value);
        if (query.Since is not null) Filter("newest_at>=${0}", query.Since.Value);
        var where = filters.Count == 0 ? "" : "WHERE " + string.Join(" AND ", filters);
        var order = query.Order switch
        {
            ReviewGroupOrder.Impact => "estimated_bytes DESC, scoped_count DESC, latest_updated_at DESC",
            ReviewGroupOrder.Newest => "newest_at DESC, severity_rank DESC, scoped_count DESC",
            _ => "severity_rank DESC, estimated_bytes DESC, scoped_count DESC, latest_updated_at DESC"
        };
        var sql = """
        WITH source AS (
            SELECT ri.id, ri.data, ri.updated_at, a.size, l.name AS library, a.data->>'platform' AS platform,
                coalesce(a.relative_path, '') AS relative_path,
                CASE
                    WHEN ri.data->>'reason' ILIKE '%unknown%' THEN 'unknown'
                    WHEN ri.data->>'reason' ILIKE '%incomplete%' THEN 'incomplete'
                    WHEN ri.data->>'reason' ILIKE '%integrity%' OR ri.data->>'reason' ILIKE '%changed%' THEN 'changed'
                    WHEN ri.data->>'reason' ILIKE '%duplicate%' THEN 'duplicates'
                    ELSE 'decisions'
                END AS category,
                __PATH_PATTERN__ AS path_pattern
            FROM review_items ri
            LEFT JOIN artifacts a ON a.id=coalesce(
                nullif((ri.data->>'payloadJson')::jsonb->>'id',''),
                nullif((ri.data->>'payloadJson')::jsonb->>'Id',''))::uuid
            LEFT JOIN library_roots l ON l.id=a.library_id
            WHERE ri.state=$1 __ENABLED__
        ), ranked AS (
            SELECT source.*,
                row_number() OVER (
                    PARTITION BY category,data->>'reason',library,platform,path_pattern
                    ORDER BY updated_at DESC,id
                ) AS scope_rank
            FROM source
        ), grouped AS (
        SELECT md5(coalesce(data->>'reason','') || '|' || coalesce(library,'') || '|' || coalesce(platform,'') || '|' || path_pattern) AS group_key,
            category, data->>'reason' AS reason, max((data->>'severity')::int) AS severity_rank,
            least(count(*),10000)::bigint AS scoped_count,
            coalesce(sum(size) FILTER (WHERE scope_rank <= 10000),0)::bigint AS estimated_bytes, library, platform, path_pattern,
            min((data->>'createdAt')::timestamptz) FILTER (WHERE scope_rank <= 10000) AS oldest_at,
            max((data->>'createdAt')::timestamptz) FILTER (WHERE scope_rank <= 10000) AS newest_at,
            CASE
                WHEN category='unknown' THEN 'Classify this path group or add a scoped exclusion rule.'
                WHEN category='incomplete' THEN 'Inspect missing bundle members before resolving.'
                WHEN category='changed' THEN 'Verify integrity evidence before accepting the change.'
                ELSE 'Review the evidence and accept, defer or resolve the exact group.'
            END AS recommended_action,
            array_agg(id ORDER BY updated_at DESC) FILTER (WHERE scope_rank <= 10000),
            CASE WHEN count(nullif(data->>'resolution','')) = count(*)
                    AND count(DISTINCT nullif(data->>'resolution','')) = 1
                THEN max(nullif(data->>'resolution','')) ELSE NULL END,
            CASE WHEN count(nullif(data->>'resolvedAt','')) = count(*)
                THEN max(nullif(data->>'resolvedAt','')::timestamptz) ELSE NULL END,
            count(*)::bigint AS total_count,
            max(updated_at) AS latest_updated_at
        FROM ranked
        GROUP BY category,data->>'reason',library,platform,path_pattern
        )
        SELECT grouped.*, count(*) OVER() AS total_groups
        FROM grouped
        __WHERE__
        ORDER BY __ORDER__
        LIMIT $2 OFFSET $3
        """.Replace("__WHERE__", where, StringComparison.Ordinal)
            .Replace("__ORDER__", order, StringComparison.Ordinal)
            .Replace("__PATH_PATTERN__", query.Grouping == ReviewGrouping.Folder ? FolderPathPatternSql : TitlePathPatternSql, StringComparison.Ordinal)
            .Replace("__ENABLED__", query.IncludeDisabledLibraries ? "" : EnabledLibrarySql, StringComparison.Ordinal);
        await using var command = dataSource.CreateCommand(sql);
        Add(command, values.ToArray());
        var result = new List<ReviewGroup>();
        long total = 0;
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), (Severity)reader.GetInt32(3),
                reader.GetInt64(4), reader.GetInt64(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetString(8),
                reader.GetFieldValue<DateTimeOffset>(9), reader.GetFieldValue<DateTimeOffset>(10), reader.GetString(11),
                reader.GetFieldValue<Guid[]>(12), reader.IsDBNull(13) ? null : reader.GetString(13),
                reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14), reader.GetInt64(15)));
            total = reader.GetInt64(17);
        }
        return new(result, page, pageSize, total);
    }

    public Task<ReviewOperation> ResolveReviewGroupAsync(IReadOnlyList<Guid> ids, int expectedCount, string resolution, string actor, CancellationToken ct) =>
        ChangeReviewGroupStateAsync(ids, expectedCount, resolution, actor, ReviewState.Open, ReviewState.Resolved, "ReviewGroupResolved", ct);
    public Task<ReviewOperation> DeferReviewGroupAsync(IReadOnlyList<Guid> ids, int expectedCount, string reason, string actor, CancellationToken ct) =>
        ChangeReviewGroupStateAsync(ids, expectedCount, reason, actor, ReviewState.Open, ReviewState.Deferred, "ReviewGroupDeferred", ct);
    public Task<ReviewOperation> ReopenReviewGroupAsync(IReadOnlyList<Guid> ids, int expectedCount, ReviewState sourceState, string reason, string actor, CancellationToken ct)
    {
        if (sourceState is not (ReviewState.Deferred or ReviewState.Resolved))
            throw new ArgumentException("Only deferred or resolved review groups can be reopened.", nameof(sourceState));
        return ChangeReviewGroupStateAsync(ids, expectedCount, reason, actor, sourceState, ReviewState.Open, "ReviewGroupReopened", ct);
    }

    public async Task<ReviewOperation> ApplyReviewGroupActionAsync(IReadOnlyList<Guid> ids, int expectedCount,
        ReviewBulkAction action, string? platform, string? pathPattern, string actor, CancellationToken ct, MediaType? mediaType = null)
    {
        var exactIds = ids.Distinct().ToArray();
        if (exactIds.Length == 0 || exactIds.Length > 10_000 || exactIds.Length != expectedCount)
            throw new ConcurrencyException("The review group scope changed; reload the preview before applying it.");
        var normalizedPlatform = string.IsNullOrWhiteSpace(platform) ? null : platform.Trim().ToLowerInvariant();
        if (action == ReviewBulkAction.AcceptPlatform && normalizedPlatform is null)
            throw new ArgumentException("A platform is required when accepting a platform classification.", nameof(platform));
        if (mediaType is MediaType.Unknown)
            throw new ArgumentException("Accepting a platform cannot keep the content type unknown.", nameof(mediaType));
        var normalizedPattern = string.IsNullOrWhiteSpace(pathPattern) ? null : pathPattern.Trim().Replace('\\', '/');
        if (action == ReviewBulkAction.ExcludeFolderPattern) LibraryContentPolicy.ExclusionPrefix(normalizedPattern);

        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var beforeReviews = new List<ReviewItem>();
        await using (var select = new NpgsqlCommand("SELECT data FROM review_items WHERE id=ANY($1) AND state='Open' ORDER BY id FOR UPDATE", connection, transaction))
        {
            select.Parameters.AddWithValue(exactIds);
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) beforeReviews.Add(Deserialize<ReviewItem>(reader.GetString(0)));
        }
        if (beforeReviews.Count != expectedCount)
            throw new ConcurrencyException("One or more review items changed after the group preview was loaded.");

        var artifactIds = beforeReviews.Select(ReviewArtifactId).Where(id => id is not null).Select(id => id!.Value).Distinct().ToArray();
        if (artifactIds.Length != expectedCount)
            throw new ConcurrencyException("This action requires one unchanged artifact for every previewed review item.");
        var beforeArtifacts = new List<Artifact>();
        await using (var select = new NpgsqlCommand("SELECT data FROM artifacts WHERE id=ANY($1) ORDER BY id FOR UPDATE", connection, transaction))
        {
            select.Parameters.AddWithValue(artifactIds);
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) beforeArtifacts.Add(Deserialize<Artifact>(reader.GetString(0)));
        }
        if (beforeArtifacts.Count != artifactIds.Length)
            throw new ConcurrencyException("One or more artifacts changed after the group preview was loaded.");

        var beforeOverrides = new List<ArtifactOverride>();
        await using (var select = new NpgsqlCommand("SELECT data FROM artifact_overrides WHERE artifact_id=ANY($1) FOR UPDATE", connection, transaction))
        {
            select.Parameters.AddWithValue(artifactIds);
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) beforeOverrides.Add(Deserialize<ArtifactOverride>(reader.GetString(0)));
        }

        // Accepting a platform also settles the content type, or the artifacts stay unknown and the
        // question returns on the next scan.
        var acceptedType = action == ReviewBulkAction.AcceptPlatform
            ? mediaType ?? LibraryContentPolicy.InferAcceptedMediaType(beforeArtifacts, normalizedPlatform!) ??
                throw new ArgumentException("The group's classification evidence does not settle one media type; choose the media type to accept.", nameof(mediaType))
            : (MediaType?)null;

        var beforeLibraries = new List<LibraryRoot>();
        var afterLibraries = new List<LibraryRoot>();
        if (action == ReviewBulkAction.ExcludeFolderPattern)
        {
            var libraryIds = beforeArtifacts.Select(item => item.LibraryId).Distinct().ToArray();
            if (libraryIds.Length != 1) throw new ConcurrencyException("A folder exclusion must remain within one library.");
            var prefix = normalizedPattern![..^1];
            if (beforeArtifacts.Any(item => !item.RelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                throw new ConcurrencyException("The proposed folder pattern no longer contains the exact previewed artifacts.");
            // A top-level folder is never excluded on behalf of files that sit deeper inside it.
            if (prefix.Count(character => character == '/') == 1 && beforeArtifacts.Any(item => item.RelativePath.Count(character => character == '/') > 1))
                throw new ArgumentException("A top-level folder cannot be excluded for files in its subfolders; exclude their own folder.", nameof(pathPattern));
            await using var selectLibrary = new NpgsqlCommand("SELECT data FROM library_roots WHERE id=$1 FOR UPDATE", connection, transaction);
            Add(selectLibrary, libraryIds[0]);
            var libraryJson = await selectLibrary.ExecuteScalarAsync(ct) as string ?? throw new ConcurrencyException("The previewed library no longer exists.");
            var library = Deserialize<LibraryRoot>(libraryJson);
            // The scan skips everything under the pattern and then reports whatever it did not see as
            // missing. Only an exclusion that hides nothing but the previewed artifacts is applied.
            var scope = await CountExclusionScopeAsync(connection, transaction, library.Id, normalizedPattern, artifactIds, ct);
            if (!scope.Safe) throw new FolderExclusionConflictException(scope);
            beforeLibraries.Add(library);
            var durablePattern = normalizedPattern[..^1] + "**";
            var exclusions = (library.Exclusions ?? []).Append(durablePattern).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray();
            var updatedLibrary = library with { Exclusions = exclusions, Version = library.Version + 1 };
            afterLibraries.Add(updatedLibrary);
            await using var updateLibrary = new NpgsqlCommand("UPDATE library_roots SET data=$2,updated_at=now() WHERE id=$1", connection, transaction);
            Add(updateLibrary, library.Id, Json(updatedLibrary));
            await updateLibrary.ExecuteNonQueryAsync(ct);
            normalizedPattern = durablePattern;
        }

        var now = DateTimeOffset.UtcNow;
        var afterArtifacts = new List<Artifact>();
        var afterOverrides = new List<ArtifactOverride>();
        var addedEvidenceIds = new List<long>();
        foreach (var artifact in beforeArtifacts)
        {
            var updated = action switch
            {
                ReviewBulkAction.ClassifySupportContent => artifact with
                {
                    State = ArtifactState.Ignored,
                    MediaType = MediaType.SupportFile,
                    Confidence = Confidence.Deterministic,
                    Platform = null,
                    Version = artifact.Version + 1
                },
                ReviewBulkAction.AcceptPlatform => artifact with
                {
                    Platform = normalizedPlatform,
                    MediaType = acceptedType!.Value,
                    Confidence = Confidence.Deterministic,
                    Version = artifact.Version + 1
                },
                ReviewBulkAction.ExcludeFolderPattern => artifact with
                {
                    State = ArtifactState.Ignored,
                    MediaType = MediaType.SupportFile,
                    Confidence = Confidence.Deterministic,
                    Platform = null,
                    Version = artifact.Version + 1
                },
                _ => throw new ArgumentOutOfRangeException(nameof(action))
            };
            afterArtifacts.Add(updated);
            await using var update = new NpgsqlCommand("UPDATE artifacts SET data=$2,updated_at=now() WHERE id=$1", connection, transaction);
            Add(update, artifact.Id, Json(updated));
            await update.ExecuteNonQueryAsync(ct);
            var evidenceValue = action switch
            {
                ReviewBulkAction.AcceptPlatform when acceptedType != artifact.MediaType => $"platform:{normalizedPlatform};media-type:{acceptedType}",
                ReviewBulkAction.AcceptPlatform => $"platform:{normalizedPlatform}",
                ReviewBulkAction.ExcludeFolderPattern => $"exclude:{normalizedPattern}",
                _ => "support-content"
            };
            var evidence = new Evidence("review.bulk-action", evidenceValue,
                "operator", "1", Confidence.Deterministic, now);
            await using var insertEvidence = new NpgsqlCommand("INSERT INTO artifact_evidence(artifact_id,data) VALUES($1,$2) RETURNING id", connection, transaction);
            Add(insertEvidence, artifact.Id, Json(evidence));
            addedEvidenceIds.Add(Convert.ToInt64(await insertEvidence.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture));
            if (action != ReviewBulkAction.ExcludeFolderPattern)
            {
                var manual = action == ReviewBulkAction.AcceptPlatform
                    ? new ArtifactOverride(artifact.Id, acceptedType, normalizedPlatform, false, actor, now)
                    : new ArtifactOverride(artifact.Id, MediaType.SupportFile, null, true, actor, now);
                afterOverrides.Add(manual);
                await using var upsertOverride = new NpgsqlCommand("INSERT INTO artifact_overrides(artifact_id,data) VALUES($1,$2) ON CONFLICT(artifact_id) DO UPDATE SET data=excluded.data,updated_at=now()", connection, transaction);
                Add(upsertOverride, artifact.Id, Json(manual));
                await upsertOverride.ExecuteNonQueryAsync(ct);
            }
        }

        var resolution = action switch
        {
            ReviewBulkAction.AcceptPlatform => $"Accepted platform {normalizedPlatform}",
            ReviewBulkAction.ExcludeFolderPattern => $"Excluded folder pattern {normalizedPattern}",
            _ => "Classified as support content"
        };
        var afterReviews = new List<ReviewItem>();
        foreach (var item in beforeReviews)
        {
            var after = item with { State = ReviewState.Resolved, Resolution = resolution, ResolvedAt = now };
            afterReviews.Add(after);
            await using var update = new NpgsqlCommand("UPDATE review_items SET state='Resolved',data=$2,updated_at=now() WHERE id=$1", connection, transaction);
            Add(update, item.Id, Json(after));
            await update.ExecuteNonQueryAsync(ct);
        }
        var changesOverrides = action != ReviewBulkAction.ExcludeFolderPattern;
        var operation = new ReviewOperation(Guid.NewGuid(), beforeReviews, resolution, actor, now, BeforeArtifacts: beforeArtifacts,
            BulkAction: action, BeforeLibraries: beforeLibraries, ScopePattern: normalizedPattern,
            BeforeOverrides: changesOverrides ? beforeOverrides : null, After: afterReviews,
            AfterArtifacts: afterArtifacts, AfterLibraries: afterLibraries,
            AfterOverrides: changesOverrides ? afterOverrides : null, AddedEvidenceIds: addedEvidenceIds);
        await using (var insert = new NpgsqlCommand("INSERT INTO review_operations(id,data,created_at) VALUES($1,$2,$3)", connection, transaction))
        { Add(insert, operation.Id, Json(operation), now); await insert.ExecuteNonQueryAsync(ct); }
        var audit = new AuditEvent(Guid.NewGuid(), actor, $"ReviewBulk{action}", "ReviewOperation", operation.Id,
            Json(new { Reviews = beforeReviews, Artifacts = beforeArtifacts }), Json(operation), Guid.NewGuid(), now);
        await using (var insert = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction))
        { Add(insert, audit.Id, Json(audit), now); await insert.ExecuteNonQueryAsync(ct); }
        await transaction.CommitAsync(ct);
        foreach (var libraryId in beforeArtifacts.Select(item => item.LibraryId).Distinct())
            await SynchronizeDiscoveredGamesAsync(libraryId, ct);
        return operation;
    }

    public async Task<FolderExclusionPreview> PreviewFolderExclusionAsync(IReadOnlyList<Guid> ids, string pathPattern, CancellationToken ct)
    {
        var pattern = pathPattern.Trim().Replace('\\', '/');
        LibraryContentPolicy.ExclusionPrefix(pattern);
        var reviews = await ListJsonAsync<ReviewItem>("SELECT data FROM review_items WHERE id=ANY($1)", ct, ids.Distinct().ToArray());
        var artifactIds = reviews.Select(ReviewArtifactId).OfType<Guid>().Distinct().ToArray();
        var artifacts = await ListJsonAsync<Artifact>("SELECT data FROM artifacts WHERE id=ANY($1)", ct, artifactIds);
        var libraryIds = artifacts.Select(item => item.LibraryId).Distinct().ToArray();
        if (libraryIds.Length != 1) throw new ConcurrencyException("A folder exclusion must remain within one library.");
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        return await CountExclusionScopeAsync(connection, null, libraryIds[0], pattern, artifactIds, ct);
    }

    /// <summary>
    /// Count the present artifacts a folder exclusion would hide. The scan matches exclusions without
    /// regard to case, so the prefix is compared the same way.
    /// </summary>
    private static async Task<FolderExclusionPreview> CountExclusionScopeAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid libraryId, string pattern, Guid[] previewedArtifactIds, CancellationToken ct)
    {
        var prefix = LibraryContentPolicy.ExclusionPrefix(pattern);
        await using var command = new NpgsqlCommand($"""
            SELECT count(*) FILTER (WHERE id=ANY($3)),count(*),
                count(*) FILTER (WHERE NOT id=ANY($3) AND data->>'mediaType'<>'{(int)MediaType.Unknown}'),
                count(*) FILTER (WHERE NOT id=ANY($3) AND data->>'mediaType'='{(int)MediaType.Unknown}')
            FROM artifacts
            WHERE library_id=$1 AND data->>'state'='{(int)ArtifactState.Present}' AND starts_with(lower(relative_path),lower($2))
            """, connection, transaction);
        command.Parameters.AddWithValue(libraryId);
        command.Parameters.Add(new NpgsqlParameter { Value = prefix, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.AddWithValue(previewedArtifactIds);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new(libraryId, pattern, reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
    }

    private static Guid? ReviewArtifactId(ReviewItem item)
    {
        try
        {
            using var payload = JsonDocument.Parse(item.PayloadJson);
            if ((payload.RootElement.TryGetProperty("id", out var id) || payload.RootElement.TryGetProperty("Id", out id)) &&
                id.ValueKind == JsonValueKind.String && Guid.TryParse(id.GetString(), out var parsed)) return parsed;
        }
        catch (JsonException) { }
        return null;
    }

    private async Task<ReviewOperation> ChangeReviewGroupStateAsync(IReadOnlyList<Guid> ids, int expectedCount, string resolution, string actor,
        ReviewState sourceState, ReviewState targetState, string auditAction, CancellationToken ct)
    {
        var exactIds = ids.Distinct().ToArray();
        if (exactIds.Length == 0 || exactIds.Length > 10_000 || exactIds.Length != expectedCount)
            throw new ConcurrencyException("The review group scope changed; reload the preview before applying it.");
        if (string.IsNullOrWhiteSpace(resolution)) throw new ArgumentException("A resolution is required.", nameof(resolution));
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var before = new List<ReviewItem>();
        await using (var select = new NpgsqlCommand("SELECT data FROM review_items WHERE id=ANY($1) AND state=$2 ORDER BY id FOR UPDATE", connection, transaction))
        {
            select.Parameters.AddWithValue(exactIds);
            select.Parameters.AddWithValue(sourceState.ToString());
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) before.Add(Deserialize<ReviewItem>(reader.GetString(0)));
        }
        if (before.Count != expectedCount)
            throw new ConcurrencyException("One or more review items changed after the group preview was loaded.");
        var resolvedAt = DateTimeOffset.UtcNow;
        var afterReviews = new List<ReviewItem>(before.Count);
        foreach (var item in before)
        {
            var after = item with
            {
                State = targetState,
                Resolution = targetState == ReviewState.Open ? null : resolution.Trim(),
                ResolvedAt = targetState == ReviewState.Resolved ? resolvedAt : null
            };
            afterReviews.Add(after);
            await using var update = new NpgsqlCommand("UPDATE review_items SET state=$2,data=$3,updated_at=now() WHERE id=$1", connection, transaction);
            Add(update, item.Id, targetState.ToString(), Json(after));
            await update.ExecuteNonQueryAsync(ct);
        }
        var operation = new ReviewOperation(Guid.NewGuid(), before, resolution.Trim(), actor, resolvedAt, After: afterReviews);
        await using (var insert = new NpgsqlCommand("INSERT INTO review_operations(id,data,created_at) VALUES($1,$2,$3)", connection, transaction))
        {
            Add(insert, operation.Id, Json(operation), operation.CreatedAt);
            await insert.ExecuteNonQueryAsync(ct);
        }
        var audit = new AuditEvent(Guid.NewGuid(), actor, auditAction, "ReviewOperation", operation.Id,
            Json(before), Json(operation), Guid.NewGuid(), resolvedAt);
        await using (var insertAudit = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction))
        {
            Add(insertAudit, audit.Id, Json(audit), audit.CreatedAt);
            await insertAudit.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return operation;
    }

    public async Task UndoReviewOperationAsync(Guid id, string actor, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        ReviewOperation operation;
        await using (var select = new NpgsqlCommand("SELECT data FROM review_operations WHERE id=$1 AND undone_at IS NULL FOR UPDATE", connection, transaction))
        {
            Add(select, id);
            var json = await select.ExecuteScalarAsync(ct) as string ?? throw new KeyNotFoundException("Active review operation not found.");
            operation = Deserialize<ReviewOperation>(json);
        }
        if (operation.After is null || operation.After.Count != operation.Before.Count)
            throw new ConcurrencyException("This legacy operation has no exact after-state and cannot be undone safely.");

        var afterReviews = operation.After.ToDictionary(item => item.Id);
        foreach (var item in operation.Before)
        {
            if (!afterReviews.TryGetValue(item.Id, out var expected))
                throw new ConcurrencyException("The review operation snapshot is incomplete and cannot be undone safely.");
            await using var restore = new NpgsqlCommand("UPDATE review_items SET state=$2,data=$3,updated_at=now() WHERE id=$1 AND state=$4 AND data=$5::jsonb", connection, transaction);
            Add(restore, item.Id, item.State.ToString(), Json(item), expected.State.ToString(), Json(expected));
            if (await restore.ExecuteNonQueryAsync(ct) != 1)
                throw new ConcurrencyException("A review item changed after this operation; reload before undoing it.");
        }

        var afterArtifacts = (operation.AfterArtifacts ?? []).ToDictionary(item => item.Id);
        if ((operation.BeforeArtifacts?.Count ?? 0) != afterArtifacts.Count)
            throw new ConcurrencyException("The artifact operation snapshot is incomplete and cannot be undone safely.");
        foreach (var artifact in operation.BeforeArtifacts ?? [])
        {
            if (!afterArtifacts.TryGetValue(artifact.Id, out var expected))
                throw new ConcurrencyException("The artifact operation snapshot is incomplete and cannot be undone safely.");
            await using var restore = new NpgsqlCommand("UPDATE artifacts SET data=$2,updated_at=now() WHERE id=$1 AND data=$3::jsonb", connection, transaction);
            Add(restore, artifact.Id, Json(artifact), Json(expected));
            if (await restore.ExecuteNonQueryAsync(ct) != 1)
                throw new ConcurrencyException("An artifact changed after this operation; reload before undoing it.");
        }

        if (operation.AfterOverrides is { Count: > 0 })
        {
            foreach (var expected in operation.AfterOverrides)
            {
                await using var removeOverride = new NpgsqlCommand("DELETE FROM artifact_overrides WHERE artifact_id=$1 AND data=$2::jsonb", connection, transaction);
                Add(removeOverride, expected.ArtifactId, Json(expected));
                if (await removeOverride.ExecuteNonQueryAsync(ct) != 1)
                    throw new ConcurrencyException("A manual artifact override changed after this operation; reload before undoing it.");
            }
            foreach (var manual in operation.BeforeOverrides ?? [])
            {
                await using var restoreOverride = new NpgsqlCommand("INSERT INTO artifact_overrides(artifact_id,data) VALUES($1,$2)", connection, transaction);
                Add(restoreOverride, manual.ArtifactId, Json(manual));
                await restoreOverride.ExecuteNonQueryAsync(ct);
            }
        }

        var afterLibraries = (operation.AfterLibraries ?? []).ToDictionary(item => item.Id);
        if ((operation.BeforeLibraries?.Count ?? 0) != afterLibraries.Count)
            throw new ConcurrencyException("The library operation snapshot is incomplete and cannot be undone safely.");
        foreach (var library in operation.BeforeLibraries ?? [])
        {
            if (!afterLibraries.TryGetValue(library.Id, out var expected))
                throw new ConcurrencyException("The library operation snapshot is incomplete and cannot be undone safely.");
            await using var restore = new NpgsqlCommand("UPDATE library_roots SET data=$2,updated_at=now() WHERE id=$1 AND data=$3::jsonb", connection, transaction);
            Add(restore, library.Id, Json(library), Json(expected));
            if (await restore.ExecuteNonQueryAsync(ct) != 1)
                throw new ConcurrencyException("A library changed after this operation; reload before undoing it.");
        }

        if (operation.AddedEvidenceIds is { Count: > 0 })
        {
            await using var removeEvidence = new NpgsqlCommand("DELETE FROM artifact_evidence WHERE id=ANY($1)", connection, transaction);
            removeEvidence.Parameters.AddWithValue(operation.AddedEvidenceIds.ToArray());
            if (await removeEvidence.ExecuteNonQueryAsync(ct) != operation.AddedEvidenceIds.Count)
                throw new ConcurrencyException("Operation evidence changed after this action; reload before undoing it.");
        }

        var undoneAt = DateTimeOffset.UtcNow;
        var undone = operation with { UndoneAt = undoneAt };
        await using (var update = new NpgsqlCommand("UPDATE review_operations SET data=$2,undone_at=$3 WHERE id=$1", connection, transaction))
        {
            Add(update, id, Json(undone), undoneAt);
            await update.ExecuteNonQueryAsync(ct);
        }
        var auditAction = operation.BulkAction is { } bulkAction ? $"ReviewBulk{bulkAction}Undone" : "ReviewOperationUndone";
        var audit = new AuditEvent(Guid.NewGuid(), actor, auditAction, "ReviewOperation", id,
            Json(operation), Json(undone), Guid.NewGuid(), undoneAt);
        await using (var insertAudit = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction))
        {
            Add(insertAudit, audit.Id, Json(audit), audit.CreatedAt);
            await insertAudit.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        foreach (var libraryId in (operation.BeforeArtifacts ?? []).Select(item => item.LibraryId).Distinct())
            await SynchronizeDiscoveredGamesAsync(libraryId, ct);
    }
    public async Task<ReviewItem> SetReviewStateAsync(Guid id, ReviewState state, string actor, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        ReviewItem before;
        string indexedState;
        await using (var select = new NpgsqlCommand("SELECT state,data FROM review_items WHERE id=$1 FOR UPDATE", connection, transaction))
        {
            Add(select, id);
            await using var reader = await select.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new KeyNotFoundException();
            indexedState = reader.GetString(0);
            before = Deserialize<ReviewItem>(reader.GetString(1));
        }
        if (!indexedState.Equals(before.State.ToString(), StringComparison.Ordinal))
            throw new ConcurrencyException("The review state and its provenance disagree; reload after repairing the review record.");
        var validTransition = state switch
        {
            ReviewState.Deferred => before.State == ReviewState.Open,
            ReviewState.Open => before.State is ReviewState.Deferred or ReviewState.Resolved,
            ReviewState.Resolved => before.State == ReviewState.Open,
            _ => false
        };
        if (!validTransition) throw new ConcurrencyException("The review state changed before this action was applied.");
        var after = before with
        {
            State = state,
            Resolution = state == ReviewState.Resolved ? before.Resolution : null,
            ResolvedAt = state == ReviewState.Resolved ? DateTimeOffset.UtcNow : null
        };
        var audit = new AuditEvent(Guid.NewGuid(), actor, "ReviewStateChanged", "ReviewItem", id, Json(before), Json(after), Guid.NewGuid(), DateTimeOffset.UtcNow);
        await using (var update = new NpgsqlCommand("UPDATE review_items SET state=$2,data=$3,updated_at=now() WHERE id=$1", connection, transaction))
        { Add(update, id, state.ToString(), Json(after)); await update.ExecuteNonQueryAsync(ct); }
        await using (var insertAudit = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction))
        { Add(insertAudit, audit.Id, Json(audit), audit.CreatedAt); await insertAudit.ExecuteNonQueryAsync(ct); }
        await transaction.CommitAsync(ct);
        return after;
    }
    public async Task<ManualResolution> ResolveReviewAsync(Guid id, string resolution, string actor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(resolution)) throw new ArgumentException("A resolution is required.", nameof(resolution));
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        ReviewItem before;
        string indexedState;
        await using (var select = new NpgsqlCommand("SELECT state,data FROM review_items WHERE id=$1 FOR UPDATE", connection, transaction))
        {
            Add(select, id);
            await using var reader = await select.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new KeyNotFoundException();
            indexedState = reader.GetString(0);
            before = Deserialize<ReviewItem>(reader.GetString(1));
        }
        if (before.State != ReviewState.Open || indexedState != ReviewState.Open.ToString())
            throw new ConcurrencyException("The review is no longer open; reload before resolving it.");
        var normalizedResolution = resolution.Trim();
        var after = before with { State = ReviewState.Resolved, Resolution = normalizedResolution, ResolvedAt = DateTimeOffset.UtcNow };
        var audit = new AuditEvent(Guid.NewGuid(), actor, "ReviewResolved", "ReviewItem", id, Json(before), Json(after), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var manualResolution = new ManualResolution(Guid.NewGuid(), id, normalizedResolution, actor, Json(before), Json(after), DateTimeOffset.UtcNow);
        await using (var update = new NpgsqlCommand("UPDATE review_items SET state='Resolved',data=$2,updated_at=now() WHERE id=$1", connection, transaction))
        { Add(update, id, Json(after)); await update.ExecuteNonQueryAsync(ct); }
        await using (var insertAudit = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction))
        { Add(insertAudit, audit.Id, Json(audit), audit.CreatedAt); await insertAudit.ExecuteNonQueryAsync(ct); }
        await using (var insertResolution = new NpgsqlCommand("INSERT INTO resolutions(id,review_item_id,data,created_at) VALUES($1,$2,$3,$4)", connection, transaction))
        { Add(insertResolution, manualResolution.Id, id, Json(manualResolution), manualResolution.CreatedAt); await insertResolution.ExecuteNonQueryAsync(ct); }
        await transaction.CommitAsync(ct);
        return manualResolution;
    }
    public async Task UndoResolutionAsync(Guid id, string actor, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        ManualResolution resolution;
        await using (var select = new NpgsqlCommand("SELECT data FROM resolutions WHERE id=$1 AND undone_at IS NULL FOR UPDATE", connection, transaction))
        {
            Add(select, id);
            var json = await select.ExecuteScalarAsync(ct) as string ?? throw new KeyNotFoundException("Active resolution not found.");
            resolution = Deserialize<ManualResolution>(json);
        }
        var before = Deserialize<ReviewItem>(resolution.BeforeJson);
        var after = Deserialize<ReviewItem>(resolution.AfterJson);
        var undone = resolution with { UndoneAt = DateTimeOffset.UtcNow };
        var audit = new AuditEvent(Guid.NewGuid(), actor, "ReviewResolutionUndone", "ReviewItem", resolution.ReviewItemId, resolution.AfterJson, resolution.BeforeJson, Guid.NewGuid(), DateTimeOffset.UtcNow);
        await using (var updateReview = new NpgsqlCommand("UPDATE review_items SET state=$2,data=$3,updated_at=now() WHERE id=$1 AND state=$4 AND data=$5::jsonb", connection, transaction))
        {
            Add(updateReview, resolution.ReviewItemId, before.State.ToString(), Json(before), after.State.ToString(), resolution.AfterJson);
            if (await updateReview.ExecuteNonQueryAsync(ct) != 1)
                throw new ConcurrencyException("The review changed after this resolution; reload before undoing it.");
        }
        await using (var updateResolution = new NpgsqlCommand("UPDATE resolutions SET data=$2,undone_at=$3 WHERE id=$1", connection, transaction))
        { Add(updateResolution, resolution.Id, Json(undone), undone.UndoneAt!); await updateResolution.ExecuteNonQueryAsync(ct); }
        await using (var insertAudit = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction))
        { Add(insertAudit, audit.Id, Json(audit), audit.CreatedAt); await insertAudit.ExecuteNonQueryAsync(ct); }
        await transaction.CommitAsync(ct);
    }
    public async Task AddClaimAsync(MetadataClaim claim, CancellationToken ct) => await ExecuteAsync("INSERT INTO metadata_claims(id,entity_type,entity_id,field,manual_lock,data,created_at) VALUES($1,$2,$3,$4,$5,$6,$7) ON CONFLICT(id) DO NOTHING", ct,
        claim.Id, claim.EntityType, claim.EntityId, claim.Field, claim.ManualLock, Json(claim), claim.CreatedAt);
    public Task<IReadOnlyList<MetadataClaim>> ListClaimsAsync(string entityType, Guid entityId, CancellationToken ct) => ListJsonAsync<MetadataClaim>("SELECT data FROM metadata_claims WHERE entity_type=$1 AND entity_id=$2 ORDER BY created_at DESC", ct, entityType, entityId);
    public async Task<Game> CreateGameAsync(string title, string actor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("Game title is required.", nameof(title));
        var game = new Game(Guid.NewGuid(), title.Trim(), DateTimeOffset.UtcNow, Origin: GameOrigin.Manual);
        var claim = ManualClaim("Game", game.Id, "title", game.Title, actor);
        var audit = new AuditEvent(Guid.NewGuid(), actor, "GameCreated", "Game", game.Id, null, Json(game), Guid.NewGuid(), DateTimeOffset.UtcNow);
        await ExecuteTransactionAsync(ct,
            ("INSERT INTO games(id,title,version,data,origin) VALUES($1,$2,$3,$4,$5)", [game.Id, game.Title, game.Version, Json(game), (int)game.Origin]),
            ("INSERT INTO metadata_claims(id,entity_type,entity_id,field,manual_lock,data,created_at) VALUES($1,$2,$3,$4,true,$5,$6)", [claim.Id, claim.EntityType, game.Id, claim.Field, Json(claim), claim.CreatedAt]),
            ("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", [audit.Id, Json(audit), audit.CreatedAt]));
        return game;
    }
    public async Task<Game> UpdateGameAsync(Guid id, string title, long expectedVersion, string actor, CancellationToken ct)
    {
        var before = await SingleJsonAsync<Game>("SELECT data FROM games WHERE id=$1", id, ct) ?? throw new KeyNotFoundException("Game not found.");
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("Game title is required.", nameof(title));
        var after = before with { Title = title.Trim(), Version = before.Version + 1 };
        await using var connection = await dataSource.OpenConnectionAsync(ct); await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var update = new NpgsqlCommand("UPDATE games SET title=$2,version=$3,data=$4,updated_at=now() WHERE id=$1 AND version=$5", connection, transaction);
        Add(update, id, after.Title, after.Version, Json(after), expectedVersion);
        if (await update.ExecuteNonQueryAsync(ct) != 1) throw new ConcurrencyException("The game changed after it was loaded.");
        var priorClaims = await ListClaimsAsync("Game", id, ct); var prior = ClaimPolicy.SelectEffective(priorClaims);
        var claim = ManualClaim("Game", id, "title", after.Title, actor, prior?.Id);
        await using var claimCommand = new NpgsqlCommand("INSERT INTO metadata_claims(id,entity_type,entity_id,field,manual_lock,data,created_at) VALUES($1,$2,$3,$4,true,$5,$6)", connection, transaction);
        Add(claimCommand, claim.Id, claim.EntityType, claim.EntityId, claim.Field, Json(claim), claim.CreatedAt); await claimCommand.ExecuteNonQueryAsync(ct);
        var audit = new AuditEvent(Guid.NewGuid(), actor, "GameUpdated", "Game", id, Json(before), Json(after), Guid.NewGuid(), DateTimeOffset.UtcNow);
        await using var auditCommand = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction); Add(auditCommand, audit.Id, Json(audit), audit.CreatedAt); await auditCommand.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct); return after;
    }
    public async Task<GameDeletionResult> DeleteGameAsync(Guid id, long expectedVersion, string actor, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        Game before;
        await using (var read = new NpgsqlCommand("SELECT data FROM games WHERE id=$1 FOR UPDATE", connection, transaction))
        {
            Add(read, id);
            var value = await read.ExecuteScalarAsync(ct);
            before = value is string json ? Deserialize<Game>(json) : throw new KeyNotFoundException("Game not found.");
        }
        if (before.Origin != GameOrigin.Manual)
            throw new ResourceConflictException("Scan-derived games cannot be deleted; remove or reclassify their source evidence instead.");
        if (before.Version != expectedVersion) throw new ConcurrencyException("The game changed after it was loaded.");
        await using (var links = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM game_library_links WHERE game_id=$1) OR EXISTS(SELECT 1 FROM game_artifact_links WHERE game_id=$1)", connection, transaction))
        {
            Add(links, id);
            if (Convert.ToBoolean(await links.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture))
                throw new ResourceConflictException("This game is linked to scanned source evidence and cannot be deleted.");
        }
        await using var mediaCommand = new NpgsqlCommand("SELECT data FROM game_media WHERE game_id=$1 ORDER BY id", connection, transaction);
        Add(mediaCommand, id);
        var media = await ReadAsync<GameMedia>(mediaCommand, ct);
        await using var revisionsCommand = new NpgsqlCommand("SELECT r.data FROM game_data_revisions r JOIN game_data_entries e ON e.id=r.entry_id WHERE e.game_id=$1 ORDER BY r.id", connection, transaction);
        Add(revisionsCommand, id);
        var revisions = await ReadAsync<GameDataRevision>(revisionsCommand, ct);
        var statements = new[]
        {
            "UPDATE wishlist_items SET game_id=NULL,version=version+1,data=jsonb_set(jsonb_set(data,'{gameId}','null'::jsonb),'{version}',to_jsonb(version+1)),updated_at=now() WHERE game_id=$1",
            "DELETE FROM game_collection_members WHERE game_id=$1",
            "DELETE FROM game_tags WHERE game_id=$1",
            "DELETE FROM game_user_states WHERE game_id=$1",
            "DELETE FROM emulator_game_settings WHERE game_id=$1",
            "DELETE FROM game_relations WHERE game_id=$1 OR related_game_id=$1",
            "DELETE FROM game_media WHERE game_id=$1",
            "DELETE FROM game_achievement_progress WHERE game_id=$1",
            "DELETE FROM browser_play_sessions WHERE game_id=$1",
            "DELETE FROM game_data_entries WHERE game_id=$1",
            "DELETE FROM game_artwork WHERE game_id=$1",
            "DELETE FROM releases WHERE game_id=$1",
            "DELETE FROM metadata_claims WHERE entity_type='Game' AND entity_id=$1",
            "DELETE FROM games WHERE id=$1 AND version=$2 AND origin=1"
        };
        for (var index = 0; index < statements.Length; index++)
        {
            await using var command = new NpgsqlCommand(statements[index], connection, transaction);
            if (index == statements.Length - 1) Add(command, id, expectedVersion); else Add(command, id);
            var affected = await command.ExecuteNonQueryAsync(ct);
            if (index == statements.Length - 1 && affected != 1)
                throw new ConcurrencyException("The game changed while it was being deleted.");
        }
        var audit = new AuditEvent(Guid.NewGuid(), actor, "GameDeleted", "Game", id, Json(before),
            Json(new { Media = media.Count, DataRevisions = revisions.Count }), Guid.NewGuid(), DateTimeOffset.UtcNow);
        await using var auditCommand = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction);
        Add(auditCommand, audit.Id, Json(audit), audit.CreatedAt); await auditCommand.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return new(before, media, revisions);
    }
    public Task<Game?> GetGameAsync(Guid id, CancellationToken ct) =>
        SingleJsonAsync<Game>($"SELECT data FROM games g WHERE id=$1 AND {CatalogVisibility.SqlPredicate()}", id, ct);
    public Task<IReadOnlyList<Game>> ListGamesAsync(CancellationToken ct) => ListJsonAsync<Game>($"SELECT data FROM games g WHERE {CatalogVisibility.SqlPredicate()} ORDER BY title", ct);
    public async Task<Page<Game>> SearchGamesAsync(GameQuery query, CancellationToken ct)
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 200);
        var (where, values) = GameFilter(query);

        await using var count = dataSource.CreateCommand("SELECT count(DISTINCT lower(g.title)) FROM games g" + where);
        Add(count, [.. values]);
        var total = Convert.ToInt64(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);

        // Deduplication keeps one row per title, so ordering by anything else has to happen outside
        // the DISTINCT ON. Sorting inside the page would only reorder what is already on screen.
        var sql = $"""
            SELECT t.data FROM (
              SELECT DISTINCT ON (lower(g.title))
                     g.data, g.title, g.updated_at,
                     -- The creation date lives in the record, not in a column of its own.
                     (g.data->>'createdAt')::timestamptz AS created_at,
                     (s.data->>'lastPlayedAt')::timestamptz AS last_played_at,
                     (s.data->>'rating')::int AS rating
              FROM games g
              LEFT JOIN game_user_states s ON s.game_id=g.id
              {where}
              ORDER BY lower(g.title),g.updated_at
            ) t
            ORDER BY {GameOrder(query.Sort)}
            LIMIT {pageSize} OFFSET {(page - 1) * pageSize}
            """;
        await using var command = dataSource.CreateCommand(sql);
        Add(command, [.. values]);
        return new(await ReadAsync<Game>(command, ct), page, pageSize, total);
    }

    private static string GameOrder(string? sort) => sort?.Trim().ToLowerInvariant() switch
    {
        "recent" => "t.created_at DESC,lower(t.title)",
        "updated" => "t.updated_at DESC,lower(t.title)",
        "played" => "t.last_played_at DESC NULLS LAST,lower(t.title)",
        "rating" => "t.rating DESC NULLS LAST,lower(t.title)",
        _ => "lower(t.title)"
    };

    private static (string Where, List<object> Values) GameFilter(GameQuery query)
    {
        var predicates = new List<string> { CatalogVisibility.SqlPredicate() };
        var values = new List<object>();
        void Add(object value, string predicate)
        {
            values.Add(value);
            predicates.Add(string.Format(CultureInfo.InvariantCulture, predicate, values.Count));
        }

        if (!string.IsNullOrWhiteSpace(query.Search)) Add($"%{query.Search.Trim()}%", "g.title ILIKE ${0}");
        if (!string.IsNullOrWhiteSpace(query.Platform))
            Add(query.Platform.Trim(), "EXISTS (SELECT 1 FROM releases r WHERE r.game_id=g.id AND r.data->>'platform'=${0})");
        if (query.Favorite is not null)
            Add(query.Favorite.Value, "coalesce((SELECT gus.favorite FROM game_user_states gus WHERE gus.game_id=g.id),false)=${0}");
        if (query.Status is not null)
            Add((int)query.Status.Value, "coalesce((SELECT gus.status FROM game_user_states gus WHERE gus.game_id=g.id),0)=${0}");
        if (query.CollectionId is not null)
            Add(query.CollectionId.Value, "EXISTS (SELECT 1 FROM game_collection_members cm WHERE cm.collection_id=${0} AND cm.game_id=g.id)");
        if (!string.IsNullOrWhiteSpace(query.Tag))
            Add(LibraryExperiencePolicy.NormalizeTag(query.Tag), "EXISTS (SELECT 1 FROM game_tags gt WHERE gt.game_id=g.id AND gt.normalized_name=${0})");
        if (query.MinimumRating is not null)
            Add(Math.Clamp(query.MinimumRating.Value, 1, 5), "coalesce((SELECT (gus.data->>'rating')::int FROM game_user_states gus WHERE gus.game_id=g.id),0)>=${0}");
        if (query.PlayableOnly)
            // One array containment over exact platform-and-container pairs, so the filter can never
            // claim a format no player accepts.
            Add(PlayableFormats.Pairs.ToArray(), """
                (EXISTS (SELECT 1 FROM game_artifact_links x
                        JOIN artifacts a ON a.id=x.artifact_id
                        WHERE x.game_id=g.id AND a.data->>'state'='0'
                          AND lower(coalesce(a.data->>'platform','')) || '|' ||
                              lower(coalesce(substring(a.relative_path from '\.[^./\\]+$'),'')) = ANY(${0}))
                 OR
                """ + " " + HasSheetBesideTrackSql("g.id", "${0}") + ")");

        return (" WHERE " + string.Join(" AND ", predicates), values);
    }
    public async Task<Page<WishlistItem>> SearchWishlistAsync(string? query, string? platform, WishlistPriority? priority, WishlistStatus? status, string? sort, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page); pageSize = Math.Clamp(pageSize, 1, 10_000);
        var predicates = new List<string>(); var values = new List<object>();
        if (!string.IsNullOrWhiteSpace(query)) { values.Add($"%{query.Trim()}%"); predicates.Add($"(title ILIKE ${values.Count} OR coalesce(data->>'notes','') ILIKE ${values.Count} OR coalesce(data->>'storeName','') ILIKE ${values.Count})"); }
        if (!string.IsNullOrWhiteSpace(platform)) { values.Add(platform.Trim()); predicates.Add($"platform=${values.Count}"); }
        if (priority is not null) { values.Add((int)priority.Value); predicates.Add($"priority=${values.Count}"); }
        if (status is not null) { values.Add((int)status.Value); predicates.Add($"status=${values.Count}"); }
        var where = predicates.Count == 0 ? "" : " WHERE " + string.Join(" AND ", predicates);
        await using var count = dataSource.CreateCommand("SELECT count(*) FROM wishlist_items" + where); Add(count, [.. values]);
        var total = Convert.ToInt64(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        var order = sort?.ToLowerInvariant() switch { "title" => "lower(title)", "release" => "release_date NULLS LAST, lower(title)", "price" => "((data->>'currentPrice')::numeric) NULLS LAST, lower(title)", "added" => "created_at DESC", _ => "priority DESC, updated_at DESC, lower(title)" };
        await using var command = dataSource.CreateCommand("SELECT data FROM wishlist_items" + where + $" ORDER BY {order} LIMIT {pageSize} OFFSET {(page - 1) * pageSize}"); Add(command, [.. values]);
        return new(await ReadAsync<WishlistItem>(command, ct), page, pageSize, total);
    }
    public async Task<WishlistSummary> GetWishlistSummaryAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT count(*) FILTER(WHERE status<>4),count(*) FILTER(WHERE priority=2 AND status<>4),count(*) FILTER(WHERE status<>4 AND release_date BETWEEN now() AND now()+interval '90 days'),count(*) FILTER(WHERE status<>4 AND (data->>'currentPrice')::numeric <= (data->>'desiredPrice')::numeric),count(*) FILTER(WHERE status=4) FROM wishlist_items");
        await using var reader = await command.ExecuteReaderAsync(ct); await reader.ReadAsync(ct);
        return new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4));
    }
    public async Task<WishlistItem> CreateWishlistItemAsync(WishlistInput input, string actor, CancellationToken ct)
    {
        ValidateWishlist(input);
        if (input.GameId is not null && await SingleJsonAsync<Game>("SELECT data FROM games WHERE id=$1", input.GameId.Value, ct) is null) throw new KeyNotFoundException("Game not found.");
        if (input.GameId is not null && await SingleJsonAsync<WishlistItem>("SELECT data FROM wishlist_items WHERE game_id=$1", input.GameId.Value, ct) is not null) throw new ResourceConflictException("This game is already on the wishlist.");
        if (input.GameId is null && await SingleJsonAsync<WishlistItem>("SELECT data FROM wishlist_items WHERE game_id IS NULL AND lower(title)=lower($1) AND coalesce(platform,'')=coalesce($2,'') AND coalesce(data->>'edition','')=coalesce($3,'') LIMIT 1", ct, input.Title.Trim(), Clean(input.Platform, 80) ?? "", Clean(input.Edition, 120) ?? "") is not null)
            throw new ResourceConflictException("This title and edition are already on the wishlist.");
        var now = DateTimeOffset.UtcNow;
        var item = new WishlistItem(Guid.NewGuid(), input.GameId, input.Title.Trim(), Clean(input.Platform, 80), input.Priority, Clean(input.Notes, 2000), now, now, Status: input.Status,
            DesiredPrice: input.DesiredPrice, CurrentPrice: input.CurrentPrice, Currency: Clean(input.Currency, 3)?.ToUpperInvariant(), StoreName: Clean(input.StoreName, 100), StoreUrl: SafeUrl(input.StoreUrl),
            Edition: Clean(input.Edition, 120), Region: Clean(input.Region, 80), ReleaseDate: input.ReleaseDate, ExternalProvider: Clean(input.ExternalProvider, 40), ExternalId: Clean(input.ExternalId, 100), ArtworkUrl: SafeUrl(input.ArtworkUrl));
        var audit = new AuditEvent(Guid.NewGuid(), actor, "WishlistItemCreated", "WishlistItem", item.Id, null, Json(item), Guid.NewGuid(), now);
        await ExecuteTransactionAsync(ct,
            ("INSERT INTO wishlist_items(id,game_id,title,platform,priority,status,release_date,version,data,created_at,updated_at) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)", [item.Id, DbValue(item.GameId), item.Title, DbValue(item.Platform), (int)item.Priority, (int)item.Status, DbValue(item.ReleaseDate), item.Version, Json(item), now, now]),
            ("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", [audit.Id, Json(audit), audit.CreatedAt]));
        return item;
    }
    public async Task<WishlistItem> UpdateWishlistItemAsync(Guid id, WishlistInput input, long expectedVersion, string actor, CancellationToken ct)
    {
        var before = await SingleJsonAsync<WishlistItem>("SELECT data FROM wishlist_items WHERE id=$1", id, ct) ?? throw new KeyNotFoundException("Wishlist item not found.");
        ValidateWishlist(input);
        if (input.GameId is not null && await SingleJsonAsync<Game>("SELECT data FROM games WHERE id=$1", input.GameId.Value, ct) is null) throw new KeyNotFoundException("Game not found.");
        if (input.GameId is not null && await SingleJsonAsync<WishlistItem>("SELECT data FROM wishlist_items WHERE game_id=$1 AND id<>$2", ct, input.GameId.Value, id) is not null) throw new ResourceConflictException("This game is already on the wishlist.");
        var after = before with
        {
            GameId = input.GameId,
            Title = input.Title.Trim(),
            Platform = Clean(input.Platform, 80),
            Priority = input.Priority,
            Notes = Clean(input.Notes, 2000),
            Status = input.Status,
            DesiredPrice = input.DesiredPrice,
            CurrentPrice = input.CurrentPrice,
            Currency = Clean(input.Currency, 3)?.ToUpperInvariant(),
            StoreName = Clean(input.StoreName, 100),
            StoreUrl = SafeUrl(input.StoreUrl),
            Edition = Clean(input.Edition, 120),
            Region = Clean(input.Region, 80),
            ReleaseDate = input.ReleaseDate,
            ExternalProvider = Clean(input.ExternalProvider, 40),
            ExternalId = Clean(input.ExternalId, 100),
            ArtworkUrl = SafeUrl(input.ArtworkUrl),
            UpdatedAt = DateTimeOffset.UtcNow,
            Version = before.Version + 1
        };
        await using var connection = await dataSource.OpenConnectionAsync(ct); await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var update = new NpgsqlCommand("UPDATE wishlist_items SET game_id=$2,title=$3,platform=$4,priority=$5,status=$6,release_date=$7,version=$8,data=$9,updated_at=$10 WHERE id=$1 AND version=$11", connection, transaction);
        Add(update, id, DbValue(after.GameId), after.Title, DbValue(after.Platform), (int)after.Priority, (int)after.Status, DbValue(after.ReleaseDate), after.Version, Json(after), after.UpdatedAt, expectedVersion);
        if (await update.ExecuteNonQueryAsync(ct) != 1) throw new ConcurrencyException("The wishlist item changed after it was loaded.");
        var audit = new AuditEvent(Guid.NewGuid(), actor, "WishlistItemUpdated", "WishlistItem", id, Json(before), Json(after), Guid.NewGuid(), after.UpdatedAt);
        await using var auditCommand = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction); Add(auditCommand, audit.Id, Json(audit), audit.CreatedAt); await auditCommand.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct); return after;
    }
    public async Task DeleteWishlistItemAsync(Guid id, long expectedVersion, string actor, CancellationToken ct)
    {
        var before = await SingleJsonAsync<WishlistItem>("SELECT data FROM wishlist_items WHERE id=$1", id, ct) ?? throw new KeyNotFoundException("Wishlist item not found.");
        if (before.Version != expectedVersion) throw new ConcurrencyException("The wishlist item changed after it was loaded.");
        var audit = new AuditEvent(Guid.NewGuid(), actor, "WishlistItemDeleted", "WishlistItem", id, Json(before), null, Guid.NewGuid(), DateTimeOffset.UtcNow);
        await ExecuteTransactionAsync(ct,
            ("DELETE FROM wishlist_items WHERE id=$1 AND version=$2", [id, expectedVersion]),
            ("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", [audit.Id, Json(audit), audit.CreatedAt]));
    }
    public async Task<int> ReconcileWishlistAsync(string actor, CancellationToken ct)
    {
        const string sql = """
        WITH unique_games AS (SELECT lower(title) title_key,(array_agg(id ORDER BY id))[1] game_id FROM games GROUP BY lower(title) HAVING count(*)=1),
        matches AS (SELECT jsonb_set(w.data,'{gameId}',to_jsonb(g.game_id)) data FROM wishlist_items w JOIN unique_games g ON g.title_key=lower(w.title) WHERE w.game_id IS NULL)
        SELECT data FROM matches;
        """;
        var candidates = await ListJsonAsync<WishlistItem>(sql, ct);
        var changed = 0;
        foreach (var candidate in candidates)
        {
            var input = new WishlistInput(candidate.GameId, candidate.Title, candidate.Platform, candidate.Priority, candidate.Notes,
                WishlistStatus.Acquired, candidate.DesiredPrice, candidate.CurrentPrice, candidate.Currency, candidate.StoreName,
                candidate.StoreUrl, candidate.Edition, candidate.Region, candidate.ReleaseDate, candidate.ExternalProvider,
                candidate.ExternalId, candidate.ArtworkUrl);
            try
            {
                await UpdateWishlistItemAsync(candidate.Id, input, candidate.Version, actor, ct);
                changed++;
            }
            catch (ConcurrencyException) { }
            catch (ResourceConflictException) { }
        }
        return changed;
    }
    /// <summary>
    /// Strip trailing GoodTools dump tags and scene release tags (<see cref="LibraryContentPolicy.GoodToolsTagPattern"/>,
    /// <see cref="LibraryContentPolicy.SceneReleaseTagPattern"/>) from a title expression. Applied twice,
    /// because either kind may follow the other.
    /// </summary>
    private static string CleanTagsSql(string expression)
    {
        string Strip(string value) =>
            $"regexp_replace(regexp_replace({value}, '{LibraryContentPolicy.GoodToolsTagPattern}', '', 'i'), '{LibraryContentPolicy.SceneReleaseTagPattern}', '', 'i')";
        return Strip(Strip(expression));
    }

    /// <summary>Strip trailing release-group, region-code and platform suffixes from a title expression.</summary>
    private static string CleanReleaseSuffixesSql(string expression) => $$"""
        btrim(regexp_replace(regexp_replace(regexp_replace(regexp_replace(
            {{expression}},
            '\s*(-\s*)?(duplex|codex|flt|reloaded|skidrow|gog|razor1911|venom|psypsp|internal-ps5b)\s*$', '', 'i'),
            '\s*(\[(u|e|j|ntsc(-[uj])?|pal|scus-[0-9]+|sles-[0-9]+|slus-[0-9]+|ul[eus]-[0-9]+)\]\s*)+$', '', 'i'),
            '\s*[\[(](usa|eur(ope)?|japan|world|australia|korea|asia|v(er(sion)?)?\s*[0-9]+)[^\])]*$', '', 'i'),
            '\s*(-?\s*)?(ps[1-5]|playstation\s*[1-5]?|psp|ps\s*vita|switch|wiiu?|gamecube|n64|snes|nes|gba|gbc|nds|3ds)\s*$', '', 'i'), ' -.')
        """;

    /// <summary>The SQL form of <see cref="LibraryContentPolicy.TitleMatchKey"/>.</summary>
    private static string TitleKeySql(string expression) =>
        $"lower(btrim(regexp_replace(translate({expression}, '{LibraryContentPolicy.TrademarkSigns}', ''), '\\s+', ' ', 'g')))";

    public async Task<int> SynchronizeDiscoveredGamesAsync(Guid libraryId, CancellationToken ct)
    {
        var sql = $$$"""
        CREATE TEMP TABLE discovered_games ON COMMIT DROP AS
        WITH raw AS (
            SELECT id AS artifact_id, data->>'platform' AS platform, relative_path,
                CASE
                    WHEN relative_path LIKE 'PC/%' THEN split_part(relative_path, '/', 2)
                    WHEN relative_path LIKE 'roms/%/%' THEN split_part(relative_path, '/', 3)
                    ELSE split_part(relative_path, '/', 1)
                END AS raw_title
            FROM artifacts
            WHERE library_id=$1 AND data->>'state'='0' AND data->>'platform' IS NOT NULL
              AND relative_path NOT LIKE 'roms/Tools/%' AND relative_path NOT LIKE 'PC/.gameyfin/%'
        ), normalized AS (
            SELECT platform, raw_title, min(relative_path) AS evidence_path,
                (array_agg(artifact_id ORDER BY relative_path))[1] AS artifact_id,
                btrim(regexp_replace(regexp_replace(
                    regexp_replace(
                        regexp_replace(
                            regexp_replace({{{CleanTagsSql("translate(regexp_replace(raw_title, '\\.(" + LibraryExperiencePolicy.TitleExtensionPattern + ")$', '', 'i'), '._', '  ')")}}},
                                '\s*\[(fitgirl( monkey)? repack|dodi repack|gog|portable|repack|update[^]]*|[a-z0-9]{6})\]\s*$', '', 'i'),
                            '\s*\((usa|europe|japan|world|australia|korea|asia)[^)]*\)(\s*\([^)]*\))*\s*$', '', 'i'),
                        '\s*[-–]\s*(duplex|codex|flt|reloaded|skidrow|gog|razor1911|venom|psypsp)\s*$', '', 'i'),
                    '\s+', ' ', 'g'), '^\d{3,5}\s*-\s*', ''), ' -.') AS folder_title
            FROM raw
            WHERE lower(raw_title) NOT IN ('covers','imgs','none','$recycle.bin','system volume information')
            GROUP BY platform, raw_title
        )
        , suffixless AS (
            -- The stored title also loses release-group, region-code and platform suffixes (the update
            -- below). The key must see the same title, or "Game [U]" and "Game (Europe)" keep two games.
            SELECT n.*, coalesce(nullif({{{CleanReleaseSuffixesSql("n.folder_title")}}}, ''), n.folder_title) AS title FROM normalized n
        )
        , keyed AS (
            SELECT c.*, {{{TitleKeySql("c.title")}}} AS title_key,
                md5('ludarium:game:' || lower(regexp_replace(c.raw_title, '\.({{{LibraryExperiencePolicy.TitleExtensionPattern}}})$', '', 'i')))::uuid AS raw_id
            FROM suffixless c WHERE btrim(c.title)<>''
        )
        SELECT k.platform, k.title, k.raw_title, k.evidence_path, k.artifact_id,
            -- Both sides are normalised, so a game keeps its identity when the stripped vocabulary
            -- grows: "Sonic md" and "Sonic" are the same game, and no duplicate is created for it.
            -- The comparison uses the folded match key, so "Game™" and "Game" are one game too.
            COALESCE((SELECT g.id FROM games g
                      WHERE {{{TitleKeySql("regexp_replace(g.title, '(\\.|\\s+)(" + LibraryExperiencePolicy.TitleExtensionPattern + ")$', '', 'i')")}}}
                            IN (k.title_key, {{{TitleKeySql("regexp_replace(k.raw_title, '\\.(" + LibraryExperiencePolicy.TitleExtensionPattern + ")$', '', 'i')")}}})
                      ORDER BY g.updated_at LIMIT 1),
                     -- Folders that only differ by tags or trademark signs and are new to the catalog
                     -- become one game: the identity of an existing one is preferred, then the first name.
                     first_value(k.raw_id) OVER (PARTITION BY k.title_key
                         ORDER BY EXISTS (SELECT 1 FROM games g WHERE g.id=k.raw_id) DESC, k.raw_title)) AS game_id
        FROM keyed k;

        INSERT INTO games(id,title,version,data,origin)
        SELECT DISTINCT ON (game_id) game_id,title,1,
            jsonb_build_object('id',game_id,'title',title,'createdAt',now(),'version',1,'origin',0),0
        FROM discovered_games
        ON CONFLICT(id) DO UPDATE SET
            title=CASE WHEN EXISTS (SELECT 1 FROM metadata_claims m
                    WHERE m.entity_type='Game' AND m.entity_id=games.id AND m.field='title' AND m.manual_lock)
                THEN games.title ELSE excluded.title END,
            origin=0,
            data=jsonb_set(CASE WHEN EXISTS (SELECT 1 FROM metadata_claims m
                    WHERE m.entity_type='Game' AND m.entity_id=games.id AND m.field='title' AND m.manual_lock)
                THEN games.data ELSE jsonb_set(games.data,'{title}',to_jsonb(excluded.title)) END,
                '{origin}','0'::jsonb),updated_at=now();

        WITH normalized_titles AS (
            SELECT g.id, btrim(regexp_replace(regexp_replace(
                regexp_replace(
                    regexp_replace(
                        regexp_replace({{{CleanTagsSql("translate(regexp_replace(g.title, '(\\.|\\s+)(" + LibraryExperiencePolicy.TitleExtensionPattern + ")$', '', 'i'), '._', '  ')")}}},
                            '\s*\[(fitgirl( monkey)? repack|dodi repack|gog|portable|repack|update[^]]*|[a-z0-9]{6})\]\s*$', '', 'i'),
                        '\s*\((usa|europe|japan|world|australia|korea|asia)[^)]*\)(\s*\([^)]*\))*\s*$', '', 'i'),
                    '\s*[-–]\s*(duplex|codex|flt|reloaded|skidrow|gog|razor1911|venom|psypsp)\s*$', '', 'i'),
                '\s+', ' ', 'g'), '^\d{3,5}\s*-\s*', ''), ' -.') AS title
            FROM games g
            WHERE NOT EXISTS (SELECT 1 FROM metadata_claims m
                              WHERE m.entity_type='Game' AND m.entity_id=g.id AND m.field='title' AND m.manual_lock)
        )
        UPDATE games g SET title=n.title, data=jsonb_set(g.data,'{title}',to_jsonb(n.title)), updated_at=now()
        FROM normalized_titles n WHERE n.id=g.id AND n.title<>'' AND n.title<>g.title;

        INSERT INTO metadata_claims(id,entity_type,entity_id,field,manual_lock,data,created_at)
        SELECT DISTINCT ON (game_id) md5('ludarium:claim:title:' || game_id::text)::uuid,'Game',game_id,'title',false,
            jsonb_build_object(
                'id',md5('ludarium:claim:title:' || game_id::text)::uuid,'entityType','Game','entityId',game_id,
                'field','title','value',title,'sourceType','DirectoryInference','sourceId',$1::text,
                'confidence',3,'evidence',jsonb_build_array(jsonb_build_object(
                    'kind','directory.game','value',evidence_path,'source','scan-grouping','sourceVersion','1',
                    'confidence',3,'observedAt',now()),jsonb_build_object(
                    'kind','directory.raw-title','value',raw_title,'source','scan-grouping','sourceVersion','1',
                    'confidence',3,'observedAt',now())),
                'manualLock',false,'createdAt',now(),'supersedesId',null),now()
        FROM discovered_games
        ON CONFLICT(id) DO UPDATE SET data=jsonb_set(metadata_claims.data,'{value}',to_jsonb(excluded.data->>'value')),
            created_at=excluded.created_at
        WHERE metadata_claims.manual_lock=false;

        INSERT INTO releases(id,game_id,title,version,data,origin)
        SELECT DISTINCT ON (game_id,platform) md5('ludarium:release:' || game_id::text || ':' || platform)::uuid,game_id,title,1,
            jsonb_build_object('id',md5('ludarium:release:' || game_id::text || ':' || platform)::uuid,
                'gameId',game_id,'title',title,'platform',platform,'region',null,'revision',null,'createdAt',now(),'version',1,'origin',0),0
        FROM discovered_games ORDER BY game_id,platform,title
        ON CONFLICT(id) DO UPDATE SET title=excluded.title,
            data=jsonb_set(releases.data,'{title}',to_jsonb(excluded.title)),updated_at=now();

        WITH cleaned AS (
            SELECT g.id,{{{CleanReleaseSuffixesSql("g.title")}}} AS title
            FROM games g
            WHERE NOT EXISTS (SELECT 1 FROM metadata_claims m
                              WHERE m.entity_type='Game' AND m.entity_id=g.id AND m.field='title' AND m.manual_lock)
        )
        UPDATE games g SET title=c.title,data=jsonb_set(g.data,'{title}',to_jsonb(c.title)),updated_at=now()
        FROM cleaned c WHERE c.id=g.id AND c.title<>'' AND c.title<>g.title;

        UPDATE releases r SET title=g.title,
            data=jsonb_set(r.data,'{title}',to_jsonb(g.title)),updated_at=now()
        FROM games g WHERE g.id=r.game_id AND r.title<>g.title;

        DELETE FROM game_library_links WHERE library_id=$1;

        INSERT INTO game_library_links(library_id,game_id)
        SELECT DISTINCT $1,game_id FROM discovered_games ON CONFLICT DO NOTHING;

        DELETE FROM game_artifact_links l
        USING artifacts a WHERE l.artifact_id=a.id AND a.library_id=$1 AND l.source='scan-grouping';

        INSERT INTO game_artifact_links(game_id,artifact_id,source,created_at)
        SELECT DISTINCT game_id,artifact_id,'scan-grouping',now() FROM discovered_games
        ON CONFLICT DO NOTHING;

        SELECT count(DISTINCT game_id)::int FROM discovered_games;
        """;
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var statements = sql.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split(";\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var index = 0; index < statements.Length - 1; index++)
        {
            await using var step = new NpgsqlCommand(statements[index], connection, transaction);
            Add(step, libraryId);
            await step.ExecuteNonQueryAsync(ct);
        }
        await using var countCommand = new NpgsqlCommand(statements[^1], connection, transaction);
        Add(countCommand, libraryId);
        var count = Convert.ToInt32(await countCommand.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
        await transaction.CommitAsync(ct);
        return count;
    }

    public async Task<IReadOnlyList<PlatformSummary>> ListPlatformsAsync(CancellationToken ct)
    {
        var visible = CatalogVisibility.SqlPredicate("g");
        var sql = $$$"""
        WITH artifact_summary AS (
            SELECT data->>'platform' AS platform, count(*)::bigint AS artifacts, coalesce(sum(size),0)::bigint AS bytes
            FROM artifacts WHERE data->>'state'='0' AND data->>'platform' IS NOT NULL GROUP BY data->>'platform'
        ), release_summary AS (
            SELECT r.data->>'platform' AS platform, count(DISTINCT lower(g.title))::bigint AS games
            FROM releases r JOIN games g ON g.id=r.game_id
            WHERE {{{visible}}}
            GROUP BY r.data->>'platform'
        )
        SELECT a.platform,a.artifacts,a.bytes,coalesce(r.games,0)::bigint
        FROM artifact_summary a LEFT JOIN release_summary r USING(platform) ORDER BY a.artifacts DESC
        """;
        await using var command = dataSource.CreateCommand(sql);
        var result = new List<PlatformSummary>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(new(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3)));
        return result;
    }
    public async Task<Release> CreateReleaseAsync(Guid gameId, string title, string? platform, string? region, string? revision, string actor, CancellationToken ct)
    {
        _ = await SingleJsonAsync<Game>("SELECT data FROM games WHERE id=$1", gameId, ct) ?? throw new KeyNotFoundException("Game not found.");
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("Release title is required.", nameof(title));
        var release = new Release(Guid.NewGuid(), gameId, title.Trim(), Clean(platform, 80), Clean(region, 80),
            Clean(revision, 80), DateTimeOffset.UtcNow, Origin: ReleaseOrigin.Manual);
        var audit = new AuditEvent(Guid.NewGuid(), actor, "ReleaseCreated", "Release", release.Id, null, Json(release), Guid.NewGuid(), DateTimeOffset.UtcNow);
        await ExecuteTransactionAsync(ct,
            ("INSERT INTO releases(id,game_id,title,version,data,origin) VALUES($1,$2,$3,$4,$5,$6)", [release.Id, gameId, release.Title, release.Version, Json(release), (int)release.Origin]),
            ("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", [audit.Id, Json(audit), audit.CreatedAt]));
        return release;
    }
    public async Task<Release> UpdateReleaseAsync(Guid id, string title, string? platform, string? region,
        string? revision, long expectedVersion, string actor, CancellationToken ct)
    {
        var before = await SingleJsonAsync<Release>("SELECT data FROM releases WHERE id=$1", id, ct)
            ?? throw new KeyNotFoundException("Release not found.");
        if (before.Origin != ReleaseOrigin.Manual)
            throw new ResourceConflictException("Scan-derived releases cannot be edited; change the source classification or metadata instead.");
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("Release title is required.", nameof(title));
        var after = before with
        {
            Title = title.Trim(),
            Platform = Clean(platform, 80),
            Region = Clean(region, 80),
            Revision = Clean(revision, 80),
            Version = before.Version + 1
        };
        var audit = new AuditEvent(Guid.NewGuid(), actor, "ReleaseUpdated", "Release", id, Json(before), Json(after),
            Guid.NewGuid(), DateTimeOffset.UtcNow);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var update = new NpgsqlCommand("UPDATE releases SET title=$2,version=$3,data=$4,updated_at=now() WHERE id=$1 AND version=$5 AND origin=1", connection, transaction);
        Add(update, id, after.Title, after.Version, Json(after), expectedVersion);
        if (await update.ExecuteNonQueryAsync(ct) != 1) throw new ConcurrencyException("The release changed after it was loaded.");
        await using var auditCommand = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction);
        Add(auditCommand, audit.Id, Json(audit), audit.CreatedAt); await auditCommand.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return after;
    }
    public async Task DeleteReleaseAsync(Guid id, long expectedVersion, string actor, CancellationToken ct)
    {
        var before = await SingleJsonAsync<Release>("SELECT data FROM releases WHERE id=$1", id, ct)
            ?? throw new KeyNotFoundException("Release not found.");
        if (before.Origin != ReleaseOrigin.Manual)
            throw new ResourceConflictException("Scan-derived releases cannot be deleted; they are reconciled from read-only source evidence.");
        var audit = new AuditEvent(Guid.NewGuid(), actor, "ReleaseDeleted", "Release", id, Json(before), null,
            Guid.NewGuid(), DateTimeOffset.UtcNow);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var delete = new NpgsqlCommand("DELETE FROM releases WHERE id=$1 AND version=$2 AND origin=1", connection, transaction);
        Add(delete, id, expectedVersion);
        if (await delete.ExecuteNonQueryAsync(ct) != 1) throw new ConcurrencyException("The release changed after it was loaded.");
        await using var auditCommand = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction);
        Add(auditCommand, audit.Id, Json(audit), audit.CreatedAt); await auditCommand.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }
    public Task<IReadOnlyList<Release>> ListReleasesAsync(Guid? gameId, CancellationToken ct) => gameId is null
        ? ListJsonAsync<Release>("SELECT data FROM releases ORDER BY title", ct)
        : ListJsonAsync<Release>("SELECT data FROM releases WHERE game_id=$1 ORDER BY title", ct, gameId.Value);

    public Task<IReadOnlyList<Release>> ListReleasesForGamesAsync(IReadOnlyList<Guid> gameIds, CancellationToken ct) =>
        gameIds.Count == 0
            ? Task.FromResult<IReadOnlyList<Release>>([])
            : ListJsonAsync<Release>("SELECT data FROM releases WHERE game_id=ANY($1) ORDER BY title", ct,
                gameIds.ToArray());
    public async Task<ArtifactDetails?> GetGameArtworkAsync(Guid gameId, CancellationToken ct)
    {
        const string sql = """
            SELECT a.id FROM artifacts a
            JOIN releases r ON r.game_id=$1
            WHERE a.data->>'state' IN ('0','3')
              AND lower(a.relative_path) ~ '\.(jpg|jpeg|png|webp)$'
              AND (a.relative_path ILIKE '%' || r.title || '%' OR a.relative_path ILIKE '%' || replace(r.title,' ','%') || '%')
              AND lower(a.relative_path) ~ '(^|/)(imgs|covers|artwork)(/|$)'
            ORDER BY CASE
                WHEN lower(a.relative_path) ~ '/covers?/cover1\.' THEN 0
                WHEN lower(a.relative_path) ~ '/covers?/' THEN 1
                ELSE 2 END, a.size
            LIMIT 1
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue(gameId);
        var id = await command.ExecuteScalarAsync(ct);
        return id is Guid artifactId ? await GetArtifactDetailsAsync(artifactId, ct) : null;
    }
    public async Task UpsertGameArtworkAsync(GameArtwork artwork, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        if (artwork.Selected)
        {
            await using var deselect = new NpgsqlCommand("UPDATE game_artwork SET selected=false,data=jsonb_set(data,'{selected}','false'::jsonb),updated_at=now() WHERE game_id=$1 AND selected AND id<>$2 AND coalesce(data->>'platform','')=coalesce($3,'')", connection, transaction);
            Add(deselect, artwork.GameId, artwork.Id, DbValue(artwork.Platform));
            await deselect.ExecuteNonQueryAsync(ct);
        }
        await using var upsert = new NpgsqlCommand("INSERT INTO game_artwork(id,game_id,selected,quality_score,data) VALUES($1,$2,$3,$4,$5) ON CONFLICT(id) DO UPDATE SET selected=excluded.selected,quality_score=excluded.quality_score,data=excluded.data,updated_at=now()", connection, transaction);
        Add(upsert, artwork.Id, artwork.GameId, artwork.Selected, artwork.QualityScore, Json(artwork));
        await upsert.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }
    // Without a platform the game-wide selection wins; a game that only has platform-scoped covers
    // shows its best one (ADR 0082). With a platform only that platform's cover or an upload counts.
    public Task<GameArtwork?> GetSelectedGameArtworkAsync(Guid gameId, CancellationToken ct, string? platform = null) =>
        SingleJsonAsync<GameArtwork>("""
            SELECT data FROM game_artwork
            WHERE game_id=$1 AND selected AND (
                $2::text IS NULL OR
                data->>'platform'=$2 OR
                (data->>'platform' IS NULL AND data->>'source'='Uploaded'))
            ORDER BY (CASE WHEN $2::text IS NULL THEN data->>'platform' IS NULL ELSE data->>'platform'=$2 END) DESC,quality_score DESC LIMIT 1
            """, ct, gameId, DbValue(platform));

    public async Task<int> RetireLegacyArtworkSelectionsAsync(CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var retired = new List<GameArtwork>();
        await using (var command = new NpgsqlCommand("""
            UPDATE game_artwork a SET selected=false, data=jsonb_set(a.data,'{selected}','false'), updated_at=now()
            WHERE a.selected AND a.data->>'platform' IS NULL
              AND coalesce(a.data->>'verificationStatus','')<>'2' AND coalesce(a.data->>'source','')<>'Uploaded'
              AND EXISTS (SELECT 1 FROM game_artwork p WHERE p.game_id=a.game_id AND p.selected AND p.data->>'platform' IS NOT NULL)
            RETURNING a.data
            """, connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) retired.Add(Deserialize<GameArtwork>(reader.GetString(0)));
        foreach (var artwork in retired)
        {
            var before = artwork with { Selected = true };
            await using var audit = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction);
            var now = DateTimeOffset.UtcNow;
            var id = Guid.NewGuid();
            Add(audit, id, Json(new AuditEvent(id, ReviewIdentity.SystemActor, "ArtworkRetiredBySystem", "Game", artwork.GameId,
                Json(before), Json(artwork), Guid.NewGuid(), now)), now);
            await audit.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return retired.Count;
    }
    public Task<IReadOnlyList<GameArtwork>> ListGameArtworkAsync(Guid gameId, CancellationToken ct) =>
        ListJsonAsync<GameArtwork>("SELECT data FROM game_artwork WHERE game_id=$1 ORDER BY selected DESC,quality_score DESC,updated_at DESC", ct, gameId);
    public async Task SelectGameArtworkAsync(Guid gameId, Guid artworkId, CancellationToken ct, string? operatorActor = null)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        string beforeJson;
        await using (var exists = new NpgsqlCommand("SELECT data FROM game_artwork WHERE game_id=$1 AND id=$2 FOR UPDATE", connection, transaction))
        {
            Add(exists, gameId, artworkId);
            beforeJson = await exists.ExecuteScalarAsync(ct) as string ?? throw new KeyNotFoundException("Artwork candidate was not found for this game.");
        }
        await using var deselect = new NpgsqlCommand("UPDATE game_artwork SET selected=false,data=jsonb_set(data,'{selected}','false'::jsonb),updated_at=now() WHERE game_id=$1 AND selected AND coalesce(data->>'platform','')=coalesce((SELECT data->>'platform' FROM game_artwork WHERE game_id=$1 AND id=$2),'')", connection, transaction);
        Add(deselect, gameId, artworkId); await deselect.ExecuteNonQueryAsync(ct);
        // An operator's choice is a manual verification: it leaves the review queue and automatic
        // enrichment never replaces it on a later run.
        await using var select = new NpgsqlCommand("""
            UPDATE game_artwork SET selected=true,
                data=CASE WHEN $3 THEN data || jsonb_build_object('selected',true,'verificationStatus',$4::int)
                     ELSE jsonb_set(data,'{selected}','true'::jsonb) END,
                updated_at=now()
            WHERE game_id=$1 AND id=$2 RETURNING data
            """, connection, transaction);
        Add(select, gameId, artworkId, operatorActor is not null, (int)ArtworkVerificationStatus.ManuallyVerified);
        var afterJson = await select.ExecuteScalarAsync(ct) as string;
        if (operatorActor is not null)
        {
            var audit = new AuditEvent(Guid.NewGuid(), operatorActor, "ArtworkSelected", "GameArtwork", artworkId,
                beforeJson, afterJson, Guid.NewGuid(), DateTimeOffset.UtcNow);
            await using var insertAudit = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction);
            Add(insertAudit, audit.Id, Json(audit), audit.CreatedAt);
            await insertAudit.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Whether a game_artwork row needs an operator's eye. Only the cover a game actually shows counts:
    /// a losing candidate's low score is not a problem to review, and a cover an operator chose or
    /// uploaded (ManuallyVerified) is settled.
    /// </summary>
    private const string ArtworkNeedsReviewPredicate =
        "selected AND coalesce(data->>'verificationStatus','')<>'2' AND (quality_score<80 OR data->>'verificationStatus' IN ('0','3'))";

    public Task<IReadOnlyList<GameArtwork>> ListArtworkNeedingReviewAsync(CancellationToken ct, int offset = 0, int limit = 1000) =>
        ListJsonAsync<GameArtwork>($"""
            SELECT data FROM (
                SELECT DISTINCT ON (game_id,coalesce(data->>'platform','')) game_id,coalesce(data->>'platform','') AS platform_key,data
                FROM game_artwork WHERE {ArtworkNeedsReviewPredicate}
                ORDER BY game_id,coalesce(data->>'platform',''),quality_score,updated_at DESC) review
            ORDER BY game_id,platform_key OFFSET $1 LIMIT $2
            """, ct, Math.Max(0, offset), Math.Clamp(limit, 1, 1000));
    public async Task<IReadOnlyList<ArtworkReviewItem>> ListArtworkReviewItemsAsync(CancellationToken ct, int offset = 0, int limit = 250)
    {
        var sql = $"""
            SELECT ga.game_id,g.title,ga.data FROM (
                SELECT DISTINCT ON (game_id,coalesce(data->>'platform','')) game_id,coalesce(data->>'platform','') AS platform_key,data
                FROM game_artwork WHERE {ArtworkNeedsReviewPredicate}
                ORDER BY game_id,coalesce(data->>'platform',''),quality_score,updated_at DESC) ga
            JOIN games g ON g.id=ga.game_id
            ORDER BY ga.game_id,ga.platform_key OFFSET $1 LIMIT $2
            """;
        await using var command = dataSource.CreateCommand(sql);
        Add(command, Math.Max(0, offset), Math.Clamp(limit, 1, 1000));
        var result = new List<ArtworkReviewItem>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(new(reader.GetGuid(0), reader.GetString(1), Deserialize<GameArtwork>(reader.GetString(2))));
        return result;
    }
    public async Task<BackgroundJob> EnqueueJobAsync(string kind, string payloadJson, string? idempotencyKey, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            var existing = await SingleJsonAsync<BackgroundJob>("SELECT data FROM jobs WHERE idempotency_key=$1", ct, idempotencyKey);
            if (existing is not null) return existing;
        }
        var now = DateTimeOffset.UtcNow;
        var job = new BackgroundJob(Guid.NewGuid(), kind, JobState.Queued, payloadJson, 0, null, 0, 3, now, now, now);
        await ExecuteAsync("INSERT INTO jobs(id,kind,state,payload,data,idempotency_key,scheduled_at) VALUES($1,$2,$3,$4::jsonb,$5,$6,$7)", ct,
            job.Id, kind, job.State.ToString(), payloadJson, Json(job), DbValue(idempotencyKey), now);
        return job;
    }
    public async Task<BackgroundJob> EnqueueJobUnlessActiveAsync(string kind, string payloadJson, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // Serialise concurrent requests for the same kind so two clicks cannot queue two runs.
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext('ludarium:job:' || $1))", connection, transaction))
        {
            gate.Parameters.Add(new NpgsqlParameter { Value = kind, NpgsqlDbType = NpgsqlDbType.Text });
            await gate.ExecuteNonQueryAsync(ct);
        }
        await using (var active = new NpgsqlCommand(
            "SELECT data FROM jobs WHERE kind=$1 AND state IN ('Queued','Leased') AND data IS NOT NULL ORDER BY scheduled_at LIMIT 1", connection, transaction))
        {
            active.Parameters.Add(new NpgsqlParameter { Value = kind, NpgsqlDbType = NpgsqlDbType.Text });
            if (await active.ExecuteScalarAsync(ct) is string existing)
            {
                await transaction.CommitAsync(ct);
                return Deserialize<BackgroundJob>(existing);
            }
        }
        var now = DateTimeOffset.UtcNow;
        var job = new BackgroundJob(Guid.NewGuid(), kind, JobState.Queued, payloadJson, 0, null, 0, 3, now, now, now);
        await using (var insert = new NpgsqlCommand("INSERT INTO jobs(id,kind,state,payload,data,idempotency_key,scheduled_at) VALUES($1,$2,$3,$4::jsonb,$5,NULL,$6)", connection, transaction))
        {
            Add(insert, job.Id, kind, job.State.ToString(), payloadJson, Json(job), now);
            await insert.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return job;
    }
    public async Task<BackgroundJob?> LeaseJobAsync(string worker, TimeSpan lease, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        const string sql = "SELECT id,data FROM jobs WHERE data IS NOT NULL AND (state='Queued' OR (state='Leased' AND lease_until<now())) AND scheduled_at<=now() ORDER BY priority DESC,scheduled_at FOR UPDATE SKIP LOCKED LIMIT 1";
        Guid id; BackgroundJob job;
        await using (var select = new NpgsqlCommand(sql, connection, transaction))
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return null;
            id = reader.GetGuid(0); job = Deserialize<BackgroundJob>(reader.GetString(1));
        }
        var leased = job with { State = JobState.Leased, LeaseOwner = worker, LeaseUntil = DateTimeOffset.UtcNow.Add(lease), Attempts = job.Attempts + 1, UpdatedAt = DateTimeOffset.UtcNow };
        await using var update = new NpgsqlCommand("UPDATE jobs SET state='Leased',lease_owner=$2,lease_until=$3,attempts=$4,data=$5 WHERE id=$1", connection, transaction);
        Add(update, id, worker, leased.LeaseUntil!, leased.Attempts, Json(leased));
        await update.ExecuteNonQueryAsync(ct); await transaction.CommitAsync(ct); return leased;
    }
    public Task UpdateJobAsync(BackgroundJob job, CancellationToken ct) => ExecuteAsync(
        "UPDATE jobs SET state=$2,lease_owner=$3,lease_until=$4,attempts=$5,data=$6,scheduled_at=$7 WHERE id=$1", ct,
        job.Id, job.State.ToString(), DbValue(job.LeaseOwner), DbValue(job.LeaseUntil), job.Attempts, Json(job), job.ScheduledAt);
    public Task<IReadOnlyList<BackgroundJob>> ListJobsAsync(CancellationToken ct) =>
        ListJsonAsync<BackgroundJob>("SELECT data FROM jobs WHERE data IS NOT NULL ORDER BY scheduled_at DESC LIMIT 200", ct);
    public Task<BackgroundJob?> GetJobAsync(Guid id, CancellationToken ct) =>
        SingleJsonAsync<BackgroundJob>("SELECT data FROM jobs WHERE id=$1", id, ct);
    public async Task RequestJobCancellationAsync(Guid id, CancellationToken ct)
    {
        var job = await GetJobAsync(id, ct) ?? throw new KeyNotFoundException("Job not found.");
        if (job.State is JobState.Completed or JobState.Cancelled or JobState.DeadLetter) return;
        var cancelled = job with
        {
            CancellationRequested = true,
            State = job.State == JobState.Queued ? JobState.Cancelled : job.State,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await UpdateJobAsync(cancelled, ct);
    }
    public async Task<BackgroundJob> RetryJobAsync(Guid id, CancellationToken ct)
    {
        var job = await GetJobAsync(id, ct) ?? throw new KeyNotFoundException("Job not found.");
        if (job.State is not (JobState.Failed or JobState.DeadLetter or JobState.Cancelled))
            throw new ConcurrencyException("Only failed, dead-lettered or cancelled jobs can be retried.");
        var retry = job with { State = JobState.Queued, CancellationRequested = false, Error = null, Attempts = 0, ScheduledAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        await UpdateJobAsync(retry, ct); return retry;
    }
    public Task UpsertProviderSnapshotAsync(ProviderSnapshot snapshot, CancellationToken ct) => ExecuteAsync(
        "INSERT INTO provider_snapshots(id,provider,data) VALUES($1,$2,$3) ON CONFLICT(provider) DO UPDATE SET data=excluded.data,updated_at=now()", ct,
        snapshot.Id, snapshot.Provider, Json(snapshot));
    public async Task<IReadOnlyList<ProviderSnapshot>> ListProviderSnapshotsAsync(CancellationToken ct)
    {
        var snapshots = await ListJsonAsync<ProviderSnapshot>("SELECT data FROM provider_snapshots ORDER BY provider", ct);
        var now = DateTimeOffset.UtcNow;
        return snapshots.Select(snapshot => snapshot.ExpiresAt <= now && snapshot.State == "Ready"
            ? snapshot with { State = "Expired", Error = "Cached provider snapshot expired; refresh required." }
            : snapshot).ToArray();
    }
    public Task<IReadOnlyList<Finding>> ListFindingsAsync(CancellationToken ct) => ListJsonAsync<Finding>("SELECT data FROM findings ORDER BY created_at DESC", ct);
    public async Task AddFindingAsync(Finding finding, CancellationToken ct) => await ExecuteAsync("INSERT INTO findings(id,data,created_at) VALUES($1,$2,$3) ON CONFLICT(id) DO NOTHING", ct, finding.Id, Json(finding), finding.CreatedAt);
    public async Task<IntegritySnapshot> CreateSnapshotAsync(string name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Snapshot name is required.", nameof(name));
        var artifacts = await ListJsonAsync<Artifact>("SELECT data FROM artifacts WHERE sha256 IS NOT NULL ORDER BY library_id,relative_path", ct);
        var items = artifacts.Where(x => x.State == ArtifactState.Present && x.Sha256 is not null)
            .Select(x => new SnapshotItem(x.LibraryId, x.RelativePath, x.Size, x.Sha256!, x.Id, null)).ToList().AsReadOnly();
        if (items.Count == 0)
            throw new SnapshotPreconditionException(
                "An integrity snapshot needs at least one present file with a SHA-256 hash. Run a full or integrity scan first.");
        var snapshot = new IntegritySnapshot(Guid.NewGuid(), name.Trim(), "1", "0.1.0", DateTimeOffset.UtcNow, items);
        await ExecuteAsync("INSERT INTO integrity_snapshots(id,name,data,created_at) VALUES($1,$2,$3,$4)", ct, snapshot.Id, snapshot.Name, Json(snapshot), snapshot.CreatedAt);
        return snapshot;
    }
    public Task<IReadOnlyList<IntegritySnapshot>> ListSnapshotsAsync(CancellationToken ct) => ListJsonAsync<IntegritySnapshot>("SELECT data FROM integrity_snapshots ORDER BY created_at DESC", ct);
    public Task<IntegritySnapshot?> GetSnapshotAsync(Guid id, CancellationToken ct) => SingleJsonAsync<IntegritySnapshot>("SELECT data FROM integrity_snapshots WHERE id=$1", id, ct);
    public async Task<OperationalSettings> GetOperationalSettingsAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT data FROM operational_settings WHERE id=1");
        var value = await command.ExecuteScalarAsync(ct);
        return value is null or DBNull ? OperationalSettings.Defaults : Deserialize<OperationalSettings>((string)value);
    }
    public async Task<OperationalSettings> SaveOperationalSettingsAsync(OperationalSettings settings, long expectedVersion, CancellationToken ct)
    {
        var current = await GetOperationalSettingsAsync(ct);
        if (current.Version != expectedVersion) throw new ConcurrencyException("Operational settings changed after they were loaded.");
        var updated = settings with
        {
            ReviewRetentionDays = Math.Clamp(settings.ReviewRetentionDays, 30, 3650),
            AuditRetentionDays = Math.Clamp(settings.AuditRetentionDays, 90, 3650),
            ExportRetentionDays = Math.Clamp(settings.ExportRetentionDays, 1, 365),
            DefaultPageSize = Math.Clamp(settings.DefaultPageSize, 20, 200),
            BackupIntervalHours = Math.Clamp(settings.BackupIntervalHours, 0, 168),
            BackupRetentionCount = Math.Clamp(settings.BackupRetentionCount, 1, 90),
            HashRateMegabytesPerSecond = Math.Clamp(settings.HashRateMegabytesPerSecond, 0, 2000),
            MaintenanceWindowStartHour = Math.Clamp(settings.MaintenanceWindowStartHour, 0, 23),
            MaintenanceWindowEndHour = Math.Clamp(settings.MaintenanceWindowEndHour, 0, 23),
            Version = current.Version + 1,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await using var command = dataSource.CreateCommand("INSERT INTO operational_settings(id,version,data) VALUES(1,$1,$2) ON CONFLICT(id) DO UPDATE SET version=excluded.version,data=excluded.data,updated_at=now() WHERE operational_settings.version=$3 RETURNING data");
        Add(command, updated.Version, Json(updated), expectedVersion);
        var saved = await command.ExecuteScalarAsync(ct);
        if (saved is null) throw new ConcurrencyException("Operational settings changed while they were being saved.");
        return Deserialize<OperationalSettings>((string)saved);
    }
    public async Task UpsertCatalogSourceAsync(CatalogSource source, CancellationToken ct) => await ExecuteAsync("INSERT INTO catalog_sources(id,name,format,version,data) VALUES($1,$2,$3,$4,$5) ON CONFLICT(id) DO UPDATE SET name=excluded.name,format=excluded.format,version=excluded.version,data=excluded.data,updated_at=now()", ct, source.Id, source.Name, source.Format, source.Version, Json(source));
    public async Task UpsertCatalogEntriesAsync(IReadOnlyList<CatalogEntry> entries, CancellationToken ct)
    {
        if (entries.Count == 0) return;
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        foreach (var entry in entries)
        {
            await using var command = new NpgsqlCommand("INSERT INTO catalog_entries(id,source_id,identity,size,sha256,sha1,crc32,data) VALUES($1,$2,$3,$4,$5,$6,$7,$8) ON CONFLICT(source_id,identity) DO UPDATE SET size=excluded.size,sha256=excluded.sha256,sha1=excluded.sha1,crc32=excluded.crc32,data=excluded.data", connection, transaction);
            Add(command, entry.Id, entry.SourceId, entry.Identity, DbValue(entry.Size), DbValue(entry.Sha256), DbValue(entry.Sha1), DbValue(entry.Crc32), Json(entry));
            await command.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }
    public Task<IReadOnlyList<CatalogSource>> ListCatalogSourcesAsync(CancellationToken ct) => ListJsonAsync<CatalogSource>("SELECT data FROM catalog_sources ORDER BY updated_at DESC", ct);
    public async Task<int> MatchCatalogAsync(Guid sourceId, CancellationToken ct)
    {
        const string sql = """
            SELECT a.id, c.id, CASE WHEN a.sha256 IS NOT NULL AND a.sha256=c.sha256 THEN 'sha256' WHEN a.sha1 IS NOT NULL AND a.sha1=c.sha1 THEN 'sha1' ELSE 'crc32' END
            FROM artifacts a JOIN catalog_entries c ON c.source_id=$1 AND ((a.sha256 IS NOT NULL AND a.sha256=c.sha256) OR (a.sha1 IS NOT NULL AND a.sha1=c.sha1) OR (a.crc32 IS NOT NULL AND a.crc32=c.crc32))
            WHERE c.size IS NULL OR c.size=a.size
            """;
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var matches = new List<(Guid Artifact, Guid Entry, string Method)>();
        await using (var query = new NpgsqlCommand(sql, connection))
        {
            query.Parameters.AddWithValue(sourceId);
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) matches.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2)));
        }
        foreach (var match in matches)
        {
            var decisive = match.Method is "sha256" or "sha1";
            var score = decisive ? 1m : 0.85m;
            var component = new MatchScoreComponent($"exact-{match.Method}", score, $"Artifact and catalog entry share {match.Method.ToUpperInvariant()} and compatible size.");
            var candidate = new MatchCandidate(DeterministicGuid(match.Artifact, match.Entry), match.Artifact, match.Entry, score, [component], decisive ? "AutoAcceptedExact" : "NeedsReview", DateTimeOffset.UtcNow);
            await using var insert = new NpgsqlCommand("INSERT INTO match_candidates(id,artifact_id,catalog_entry_id,state,data,created_at) VALUES($1,$2,$3,$4,$5,$6) ON CONFLICT(artifact_id,catalog_entry_id) DO UPDATE SET state=excluded.state,data=excluded.data", connection);
            Add(insert, candidate.Id, candidate.ArtifactId, candidate.CatalogEntryId, candidate.State, Json(candidate), candidate.CreatedAt);
            await insert.ExecuteNonQueryAsync(ct);
            if (!decisive)
            {
                var review = new ReviewItem(DeterministicGuid(candidate.Id, Guid.Empty), "Catalog ambiguity", Severity.Notice, ReviewState.Open,
                    Json(new { candidate.Id, candidate.ArtifactId, candidate.CatalogEntryId, candidate.Components }), DateTimeOffset.UtcNow);
                // A catalog replay must never reset a review decision or make the indexed state column
                // disagree with its immutable decision/provenance snapshot. The deterministic id means
                // the existing item already represents this exact artifact/catalog candidate.
                await using var reviewInsert = new NpgsqlCommand("INSERT INTO review_items(id,state,data) VALUES($1,$2,$3) ON CONFLICT(id) DO NOTHING", connection);
                Add(reviewInsert, review.Id, review.State.ToString(), Json(review));
                await reviewInsert.ExecuteNonQueryAsync(ct);
            }
        }
        return matches.Count;
    }
    public Task<IReadOnlyList<MatchCandidate>> ListMatchCandidatesAsync(CancellationToken ct) => ListJsonAsync<MatchCandidate>("SELECT data FROM match_candidates ORDER BY created_at DESC", ct);

    private async Task ExecuteAsync(string sql, CancellationToken ct, params object[] values)
    { await using var cmd = dataSource.CreateCommand(sql); Add(cmd, values); await cmd.ExecuteNonQueryAsync(ct); }
    private async Task ExecuteTransactionAsync(CancellationToken ct, params (string Sql, object[] Values)[] statements)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        foreach (var (sql, values) in statements)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            Add(command, values);
            await command.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }
    private async Task<T?> SingleJsonAsync<T>(string sql, Guid id, CancellationToken ct) => await SingleJsonAsync<T>(sql, ct, id);
    private async Task<T?> SingleJsonAsync<T>(string sql, CancellationToken ct, params object[] values)
    { await using var cmd = dataSource.CreateCommand(sql); Add(cmd, values); var value = await cmd.ExecuteScalarAsync(ct); return value is null or DBNull ? default : Deserialize<T>((string)value); }
    private async Task<IReadOnlyList<T>> ListJsonAsync<T>(string sql, CancellationToken ct, params object[] values)
    { await using var cmd = dataSource.CreateCommand(sql); Add(cmd, values); return await ReadAsync<T>(cmd, ct); }
    private static async Task<IReadOnlyList<T>> ReadAsync<T>(NpgsqlCommand cmd, CancellationToken ct)
    { var result = new List<T>(); await using var reader = await cmd.ExecuteReaderAsync(ct); while (await reader.ReadAsync(ct)) result.Add(Deserialize<T>(reader.GetString(0))); return result; }
    private static string Json<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);
    private static T Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, JsonOptions) ?? throw new InvalidDataException("Stored JSON was invalid.");
    private static object DbValue(object? value) => value ?? DBNull.Value;
    private static string? Clean(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= maximumLength ? trimmed : trimmed[..maximumLength];
    }
    private static void ValidateWishlist(WishlistInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Title)) throw new ArgumentException("A wishlist title is required.");
        if (input.Title.Trim().Length > 200) throw new ArgumentException("A wishlist title cannot exceed 200 characters.");
        if (input.DesiredPrice is < 0 || input.CurrentPrice is < 0) throw new ArgumentException("Prices cannot be negative.");
    }
    private static string? SafeUrl(string? value)
    {
        var cleaned = Clean(value, 2000);
        if (cleaned is null) return null;
        return Uri.TryCreate(cleaned, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" ? uri.ToString() : null;
    }
    private static MetadataClaim ManualClaim(string entityType, Guid entityId, string field, string value, string actor, Guid? supersedesId = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new MetadataClaim(Guid.NewGuid(), entityType, entityId, field, value, "Manual", actor, Confidence.Deterministic,
            [new Evidence("operator-decision", value, "local-user", "1", Confidence.Deterministic, now)], true, now, supersedesId);
    }
    private static Guid DeterministicGuid(Guid left, Guid right)
    {
        Span<byte> input = stackalloc byte[32]; left.TryWriteBytes(input[..16]); right.TryWriteBytes(input[16..]);
        return new Guid(System.Security.Cryptography.SHA256.HashData(input)[..16]);
    }
    private static void Add(NpgsqlCommand cmd, params object[] values) { foreach (var value in values) { var p = cmd.Parameters.Add(new NpgsqlParameter { Value = value }); if (value is string s && IsJsonDocument(s)) p.NpgsqlDbType = NpgsqlDbType.Jsonb; } }

    /// <summary>
    /// Whether a string parameter is a serialized document bound for a jsonb column. Looking only at
    /// the first character bound a library path or title such as "[BIOS] ..." or "[Hack] ..." as
    /// JSON, which PostgreSQL rejected and which failed the whole scan.
    /// </summary>
    private static bool IsJsonDocument(string value)
    {
        if (value.Length < 2 || !(value[0] == '{' && value[^1] == '}' || value[0] == '[' && value[^1] == ']')) return false;
        try
        {
            using var document = JsonDocument.Parse(value);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
