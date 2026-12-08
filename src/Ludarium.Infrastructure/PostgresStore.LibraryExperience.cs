using System.Globalization;
using Ludarium.Application;
using Ludarium.Domain;
using Npgsql;

namespace Ludarium.Infrastructure;

public sealed partial class PostgresStore
{
    internal static readonly (string Id, string Name, string Category, string[] Aliases, bool MetadataOnly)[] BuiltInPlatforms =
    [
        ("windows", "Windows PC", "Computer", ["pc", "win", "windows-pc"], false),
        ("dos", "MS-DOS", "Computer", ["msdos"], true),
        ("linux", "Linux", "Computer", [], true),
        ("macintosh", "Apple Macintosh", "Computer", ["mac", "macos"], true),
        ("amiga", "Commodore Amiga", "Computer", [], true),
        ("amiga-cd32", "Amiga CD32", "Console", ["cd32"], true),
        ("c64", "Commodore 64", "Computer", ["commodore-64"], true),
        ("zx-spectrum", "ZX Spectrum", "Computer", ["zxspectrum"], true),
        ("atari-st", "Atari ST", "Computer", ["atarist"], true),
        ("pc-98", "NEC PC-9800", "Computer", ["pc98"], true),
        ("flash", "Adobe Flash", "Computer", ["swf"], true),
        ("scummvm", "ScummVM", "Computer", [], true),
        ("nes", "Nintendo Entertainment System", "Nintendo", ["famicom"], false),
        ("fds", "Famicom Disk System", "Nintendo", [], true),
        ("snes", "Super Nintendo Entertainment System", "Nintendo", ["sfc", "super-famicom"], false),
        ("n64", "Nintendo 64", "Nintendo", ["nintendo-64"], false),
        ("n64dd", "Nintendo 64DD", "Nintendo", [], true),
        ("gamecube", "Nintendo GameCube", "Nintendo", ["gc", "ngc"], true),
        ("wii", "Nintendo Wii", "Nintendo", [], true),
        ("wii-u", "Nintendo Wii U", "Nintendo", ["wiiu"], true),
        ("switch", "Nintendo Switch", "Nintendo", ["nsw"], true),
        ("switch2", "Nintendo Switch 2", "Nintendo", ["ns2", "switch 2"], true),
        ("gb", "Nintendo Game Boy", "Nintendo", ["game-boy"], false),
        ("gbc", "Nintendo Game Boy Color", "Nintendo", ["game-boy-color"], false),
        ("gba", "Nintendo Game Boy Advance", "Nintendo", ["game-boy-advance"], false),
        ("nds", "Nintendo DS", "Nintendo", ["ds"], false),
        ("3ds", "Nintendo 3DS", "Nintendo", ["n3ds"], true),
        ("virtual-boy", "Nintendo Virtual Boy", "Nintendo", ["vb"], true),
        ("pokemon-mini", "Pokémon Mini", "Nintendo", [], true),
        ("psx", "Sony PlayStation", "PlayStation", ["ps1", "playstation"], true),
        ("ps2", "Sony PlayStation 2", "PlayStation", ["playstation-2"], true),
        ("ps3", "Sony PlayStation 3", "PlayStation", ["playstation-3"], true),
        ("ps4", "Sony PlayStation 4", "PlayStation", ["playstation-4"], true),
        ("ps5", "Sony PlayStation 5", "PlayStation", ["playstation-5"], true),
        ("psp", "PlayStation Portable", "PlayStation", [], true),
        ("psvita", "PlayStation Vita", "PlayStation", ["vita"], true),
        ("xbox", "Microsoft Xbox", "Xbox", ["xbox-original"], true),
        ("xbox-360", "Microsoft Xbox 360", "Xbox", ["xbox360"], true),
        ("xbox-one", "Microsoft Xbox One", "Xbox", ["xboxone"], true),
        ("xbox-series", "Xbox Series X|S", "Xbox", ["series-x", "series-s"], true),
        ("master-system", "Sega Master System", "Sega", ["sms"], false),
        ("genesis", "Sega Genesis / Mega Drive", "Sega", ["megadrive", "mega-drive"], false),
        ("sega-cd", "Sega CD / Mega-CD", "Sega", ["megacd"], true),
        ("sega-32x", "Sega 32X", "Sega", ["32x"], true),
        ("saturn", "Sega Saturn", "Sega", [], true),
        ("dreamcast", "Sega Dreamcast", "Sega", ["dc"], true),
        ("game-gear", "Sega Game Gear", "Sega", ["gamegear", "gg"], false),
        ("sg-1000", "Sega SG-1000", "Sega", [], false),
        ("atari-2600", "Atari 2600", "Atari", ["a2600"], true),
        ("atari-5200", "Atari 5200", "Atari", ["a5200"], true),
        ("atari-7800", "Atari 7800", "Atari", ["a7800"], true),
        ("atari-jaguar", "Atari Jaguar", "Atari", ["jaguar"], true),
        ("atari-lynx", "Atari Lynx", "Atari", ["lynx"], true),
        ("neo-geo", "SNK Neo Geo", "SNK", ["neogeo"], true),
        ("neo-geo-cd", "SNK Neo Geo CD", "SNK", ["neogeocd"], true),
        ("neo-geo-pocket", "Neo Geo Pocket", "SNK", ["ngp"], true),
        ("neo-geo-pocket-color", "Neo Geo Pocket Color", "SNK", ["ngpc"], true),
        ("pc-engine", "NEC PC Engine / TurboGrafx-16", "NEC", ["tg16", "turbografx-16"], true),
        ("pc-engine-cd", "PC Engine CD", "NEC", ["tg-cd", "turbografx-cd"], true),
        ("pc-fx", "NEC PC-FX", "NEC", [], true),
        ("3do", "3DO Interactive Multiplayer", "Other", [], true),
        ("colecovision", "ColecoVision", "Other", [], true),
        ("intellivision", "Mattel Intellivision", "Other", [], true),
        ("odyssey2", "Magnavox Odyssey²", "Other", ["videopac"], true),
        ("vectrex", "GCE Vectrex", "Other", [], true),
        ("wonderswan", "Bandai WonderSwan", "Other", ["ws"], true),
        ("wonderswan-color", "Bandai WonderSwan Color", "Other", ["wsc"], true),
        ("arcade", "Arcade", "Arcade", ["mame", "fbneo"], true),
        ("pico-8", "PICO-8", "Fantasy console", ["pico8"], true)
    ];

    private async Task SeedBuiltInPlatformsAsync(CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        foreach (var item in BuiltInPlatforms)
        {
            var definition = new PlatformDefinition(item.Id, item.Name, item.Category, item.Aliases,
                item.MetadataOnly, false, true, DateTimeOffset.UtcNow);
            await using var command = new NpgsqlCommand("INSERT INTO platform_definitions(id,custom,enabled,version,data,updated_at) VALUES($1,false,true,1,$2,$3) ON CONFLICT(id) DO NOTHING", connection, transaction);
            Add(command, definition.Id, Json(definition), definition.UpdatedAt);
            await command.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<GameGroup>> ListCollectionsAsync(CancellationToken ct)
    {
        var collections = await ListJsonAsync<GameGroup>("SELECT data FROM game_collections ORDER BY (data->>'pinned')::boolean DESC,lower(name)", ct);
        var result = new List<GameGroup>(collections.Count);
        foreach (var collection in collections)
            result.Add(collection with { GameCount = await CountCollectionGamesAsync(collection, ct) });
        return result;
    }

    public async Task<GameGroup?> GetCollectionAsync(Guid id, CancellationToken ct)
    {
        var collection = await SingleJsonAsync<GameGroup>("SELECT data FROM game_collections WHERE id=$1", id, ct);
        return collection is null ? null : collection with { GameCount = await CountCollectionGamesAsync(collection, ct) };
    }

    public async Task<GameGroup> CreateCollectionAsync(GameCollectionInput input, string actor, CancellationToken ct)
    {
        input = LibraryExperiencePolicy.Normalize(input);
        var now = DateTimeOffset.UtcNow;
        var collection = new GameGroup(Guid.NewGuid(), input.Name, input.Description, input.Kind, input.Rule,
            input.Pinned, now, now);
        var audit = Audit(actor, "GameCollectionCreated", "GameCollection", collection.Id, null, collection, now);
        try
        {
            await ExecuteTransactionAsync(ct,
                ("INSERT INTO game_collections(id,name,kind,version,data,created_at,updated_at) VALUES($1,$2,$3,$4,$5,$6,$7)", [collection.Id, collection.Name, (int)collection.Kind, collection.Version, Json(collection), now, now]),
                ("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", [audit.Id, Json(audit), now]));
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ResourceConflictException("A collection with this name already exists.");
        }
        return collection;
    }

    public async Task<GameGroup> UpdateCollectionAsync(Guid id, GameCollectionInput input, long expectedVersion, string actor, CancellationToken ct)
    {
        input = LibraryExperiencePolicy.Normalize(input);
        var before = await SingleJsonAsync<GameGroup>("SELECT data FROM game_collections WHERE id=$1", id, ct) ?? throw new KeyNotFoundException("Collection not found.");
        if (before.Version != expectedVersion) throw new ConcurrencyException("The collection changed after it was loaded.");
        var after = before with { Name = input.Name, Description = input.Description, Kind = input.Kind, Rule = input.Rule, Pinned = input.Pinned, UpdatedAt = DateTimeOffset.UtcNow, Version = before.Version + 1, GameCount = 0 };
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        try
        {
            await using var update = new NpgsqlCommand("UPDATE game_collections SET name=$2,kind=$3,version=$4,data=$5,updated_at=$6 WHERE id=$1 AND version=$7", connection, transaction);
            Add(update, id, after.Name, (int)after.Kind, after.Version, Json(after), after.UpdatedAt, expectedVersion);
            if (await update.ExecuteNonQueryAsync(ct) != 1) throw new ConcurrencyException("The collection changed while it was being saved.");
            if (after.Kind != CollectionKind.Static)
            {
                await using var clear = new NpgsqlCommand("DELETE FROM game_collection_members WHERE collection_id=$1", connection, transaction);
                Add(clear, id); await clear.ExecuteNonQueryAsync(ct);
            }
            var audit = Audit(actor, "GameCollectionUpdated", "GameCollection", id, before, after, after.UpdatedAt);
            await using var auditCommand = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction);
            Add(auditCommand, audit.Id, Json(audit), audit.CreatedAt); await auditCommand.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ResourceConflictException("A collection with this name already exists.");
        }
        return after with { GameCount = await CountCollectionGamesAsync(after, ct) };
    }

    public async Task DeleteCollectionAsync(Guid id, long expectedVersion, string actor, CancellationToken ct)
    {
        var before = await SingleJsonAsync<GameGroup>("SELECT data FROM game_collections WHERE id=$1", id, ct) ?? throw new KeyNotFoundException("Collection not found.");
        if (before.Version != expectedVersion) throw new ConcurrencyException("The collection changed after it was loaded.");
        var audit = Audit(actor, "GameCollectionDeleted", "GameCollection", id, before, null, DateTimeOffset.UtcNow);
        await ExecuteTransactionAsync(ct,
            ("DELETE FROM game_collection_members WHERE collection_id=$1", [id]),
            ("DELETE FROM game_collections WHERE id=$1 AND version=$2", [id, expectedVersion]),
            ("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", [audit.Id, Json(audit), audit.CreatedAt]));
    }

    public async Task AddCollectionGameAsync(Guid collectionId, Guid gameId, string actor, CancellationToken ct)
    {
        var collection = await GetCollectionAsync(collectionId, ct) ?? throw new KeyNotFoundException("Collection not found.");
        if (collection.Kind != CollectionKind.Static) throw new ResourceConflictException("Smart and virtual collections are populated by their rules.");
        await RequireGameAsync(gameId, ct);
        var now = DateTimeOffset.UtcNow;
        var audit = Audit(actor, "CollectionGameAdded", "GameCollection", collectionId, null, new { gameId }, now);
        await ExecuteTransactionAsync(ct,
            ("INSERT INTO game_collection_members(collection_id,game_id,added_at) VALUES($1,$2,$3) ON CONFLICT DO NOTHING", [collectionId, gameId, now]),
            ("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", [audit.Id, Json(audit), now]));
    }

    public async Task RemoveCollectionGameAsync(Guid collectionId, Guid gameId, string actor, CancellationToken ct)
    {
        var collection = await GetCollectionAsync(collectionId, ct) ?? throw new KeyNotFoundException("Collection not found.");
        if (collection.Kind != CollectionKind.Static) throw new ResourceConflictException("Smart and virtual collections are populated by their rules.");
        var now = DateTimeOffset.UtcNow;
        var audit = Audit(actor, "CollectionGameRemoved", "GameCollection", collectionId, new { gameId }, null, now);
        await ExecuteTransactionAsync(ct,
            ("DELETE FROM game_collection_members WHERE collection_id=$1 AND game_id=$2", [collectionId, gameId]),
            ("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", [audit.Id, Json(audit), now]));
    }

    public async Task<Page<Game>> SearchCollectionGamesAsync(Guid collectionId, int page, int pageSize, CancellationToken ct)
    {
        var collection = await GetCollectionAsync(collectionId, ct) ?? throw new KeyNotFoundException("Collection not found.");
        page = Math.Max(1, page); pageSize = Math.Clamp(pageSize, 1, 200);
        var (where, values) = CollectionFilter(collection);
        await using var count = dataSource.CreateCommand("SELECT count(*) FROM games g" + where); Add(count, values);
        var total = Convert.ToInt64(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        await using var command = dataSource.CreateCommand("SELECT g.data FROM games g" + where + $" ORDER BY lower(g.title),g.id LIMIT {pageSize} OFFSET {(page - 1) * pageSize}"); Add(command, values);
        return new(await ReadAsync<Game>(command, ct), page, pageSize, total);
    }

    private async Task<long> CountCollectionGamesAsync(GameGroup collection, CancellationToken ct)
    {
        var (where, values) = CollectionFilter(collection);
        await using var command = dataSource.CreateCommand("SELECT count(*) FROM games g" + where); Add(command, values);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static (string Sql, object[] Values) CollectionFilter(GameGroup collection)
    {
        var predicates = new List<string> { CatalogVisibility.SqlPredicate("g") };
        var values = new List<object>();
        void AddValue(object value, string predicate) { values.Add(value); predicates.Add(string.Format(CultureInfo.InvariantCulture, predicate, values.Count)); }
        if (collection.Kind == CollectionKind.Static)
            AddValue(collection.Id, "EXISTS (SELECT 1 FROM game_collection_members cm WHERE cm.collection_id=${0} AND cm.game_id=g.id)");
        else
        {
            var rule = collection.Rule ?? new CollectionRule();
            if (!string.IsNullOrWhiteSpace(rule.Query)) AddValue($"%{rule.Query.Trim()}%", "(g.title ILIKE ${0} OR EXISTS (SELECT 1 FROM metadata_claims mc WHERE mc.entity_id=g.id AND mc.value ILIKE ${0}))");
            if (!string.IsNullOrWhiteSpace(rule.Platform)) AddValue(rule.Platform.Trim(), "EXISTS (SELECT 1 FROM releases r WHERE r.game_id=g.id AND r.data->>'platform'=${0})");
            foreach (var tag in rule.Tags ?? []) AddValue(tag, "EXISTS (SELECT 1 FROM game_tags gt WHERE gt.game_id=g.id AND gt.normalized_name=${0})");
            if (rule.Status is not null) AddValue((int)rule.Status.Value, "coalesce((SELECT gus.status FROM game_user_states gus WHERE gus.game_id=g.id),0)=${0}");
            if (rule.Favorite is not null) AddValue(rule.Favorite.Value, "coalesce((SELECT gus.favorite FROM game_user_states gus WHERE gus.game_id=g.id),false)=${0}");
            if (!string.IsNullOrWhiteSpace(rule.MetadataField))
            {
                values.Add(rule.MetadataField.Trim());
                var predicate = $"EXISTS (SELECT 1 FROM metadata_claims mc WHERE mc.entity_id=g.id AND mc.field=${values.Count}";
                if (!string.IsNullOrWhiteSpace(rule.MetadataValue))
                {
                    values.Add($"%{rule.MetadataValue.Trim()}%");
                    predicate += $" AND mc.value ILIKE ${values.Count}";
                }
                predicates.Add(predicate + ")");
            }
        }
        return (" WHERE " + string.Join(" AND ", predicates), [.. values]);
    }

    public async Task<IReadOnlyList<TagSummary>> ListTagsAsync(CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT min(data->>'name'),normalized_name,count(DISTINCT game_id) FROM game_tags GROUP BY normalized_name ORDER BY normalized_name");
        var result = new List<TagSummary>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)));
        return result;
    }

    public Task<IReadOnlyList<GameTag>> ListGameTagsAsync(Guid gameId, CancellationToken ct) =>
        ListJsonAsync<GameTag>("SELECT data FROM game_tags WHERE game_id=$1 ORDER BY normalized_name,created_at", ct, gameId);

    public async Task<GameTag> AddGameTagAsync(Guid gameId, string name, string actor, CancellationToken ct)
    {
        await RequireGameAsync(gameId, ct);
        var normalized = LibraryExperiencePolicy.NormalizeTag(name);
        var existing = await SingleJsonAsync<GameTag>("SELECT data FROM game_tags WHERE game_id=$1 AND normalized_name=$2 AND data->>'sourceType'='Manual' LIMIT 1", ct, gameId, normalized);
        if (existing is not null) return existing;
        var tag = new GameTag(Guid.NewGuid(), gameId, name.Trim(), normalized, "Manual", actor,
            Confidence.Deterministic, true, DateTimeOffset.UtcNow);
        var audit = Audit(actor, "GameTagAdded", "Game", gameId, null, tag, tag.CreatedAt);
        await ExecuteTransactionAsync(ct,
            ("INSERT INTO game_tags(id,game_id,normalized_name,data,created_at) VALUES($1,$2,$3,$4,$5)", [tag.Id, gameId, normalized, Json(tag), tag.CreatedAt]),
            ("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", [audit.Id, Json(audit), audit.CreatedAt]));
        return tag;
    }

    public async Task DeleteGameTagAsync(Guid gameId, Guid tagId, string actor, CancellationToken ct)
    {
        var before = await SingleJsonAsync<GameTag>("SELECT data FROM game_tags WHERE id=$1 AND game_id=$2", ct, tagId, gameId) ?? throw new KeyNotFoundException("Tag not found.");
        if (!before.ManualLock) throw new ResourceConflictException("Provider tags remain as provenance and cannot be deleted manually.");
        var audit = Audit(actor, "GameTagDeleted", "Game", gameId, before, null, DateTimeOffset.UtcNow);
        await ExecuteTransactionAsync(ct,
            ("DELETE FROM game_tags WHERE id=$1 AND game_id=$2", [tagId, gameId]),
            ("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", [audit.Id, Json(audit), audit.CreatedAt]));
    }

    public async Task<GameUserState> GetGameUserStateAsync(Guid gameId, CancellationToken ct)
    {
        await RequireGameAsync(gameId, ct);
        return await SingleJsonAsync<GameUserState>("SELECT data FROM game_user_states WHERE game_id=$1", gameId, ct) ?? GameUserState.Empty(gameId);
    }

    public async Task<GameUserState> SaveGameUserStateAsync(Guid gameId, GameUserStateInput input, long expectedVersion, string actor, CancellationToken ct)
    {
        await RequireGameAsync(gameId, ct);
        input = LibraryExperiencePolicy.Normalize(input);
        var before = await SingleJsonAsync<GameUserState>("SELECT data FROM game_user_states WHERE game_id=$1", gameId, ct);
        var currentVersion = before?.Version ?? 0;
        if (currentVersion != expectedVersion) throw new ConcurrencyException("Personal game state changed after it was loaded.");
        var now = DateTimeOffset.UtcNow;
        var after = new GameUserState(gameId, input.Favorite, input.Status, input.Rating, input.Difficulty,
            input.CompletionPercent, input.Notes, input.PlayCount, input.LastPlayedAt, now, currentVersion + 1);
        var audit = Audit(actor, "GameUserStateSaved", "Game", gameId, before, after, now);
        await using var connection = await dataSource.OpenConnectionAsync(ct); await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var command = before is null
            ? new NpgsqlCommand("INSERT INTO game_user_states(game_id,status,favorite,version,data,updated_at) VALUES($1,$2,$3,$4,$5,$6)", connection, transaction)
            : new NpgsqlCommand("UPDATE game_user_states SET status=$2,favorite=$3,version=$4,data=$5,updated_at=$6 WHERE game_id=$1 AND version=$7", connection, transaction);
        Add(command, gameId, (int)after.Status, after.Favorite, after.Version, Json(after), now);
        if (before is not null) command.Parameters.AddWithValue(expectedVersion);
        if (await command.ExecuteNonQueryAsync(ct) != 1) throw new ConcurrencyException("Personal game state changed while it was being saved.");
        await using var auditCommand = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction);
        Add(auditCommand, audit.Id, Json(audit), now); await auditCommand.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct); return after;
    }

    public async Task<GameUserState> RecordGamePlayedAsync(Guid gameId, string actor, CancellationToken ct)
    {
        await RequireGameAsync(gameId, ct);
        var now = DateTimeOffset.UtcNow;
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using (var gameLock = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(($1)::text,0))", connection, transaction))
        {
            gameLock.Parameters.AddWithValue(gameId);
            await gameLock.ExecuteNonQueryAsync(ct);
        }
        GameUserState? before;
        await using (var read = new NpgsqlCommand("SELECT data FROM game_user_states WHERE game_id=$1 FOR UPDATE", connection, transaction))
        {
            read.Parameters.AddWithValue(gameId);
            var value = await read.ExecuteScalarAsync(ct);
            before = value is null or DBNull ? null : System.Text.Json.JsonSerializer.Deserialize<GameUserState>((string)value, JsonOptions);
        }
        var current = before ?? GameUserState.Empty(gameId);
        var after = current with
        {
            PlayCount = current.PlayCount == int.MaxValue ? int.MaxValue : current.PlayCount + 1,
            LastPlayedAt = now,
            UpdatedAt = now,
            Version = current.Version + 1,
        };
        await using (var save = before is null
            ? new NpgsqlCommand("INSERT INTO game_user_states(game_id,status,favorite,version,data,updated_at) VALUES($1,$2,$3,$4,$5,$6)", connection, transaction)
            : new NpgsqlCommand("UPDATE game_user_states SET status=$2,favorite=$3,version=$4,data=$5,updated_at=$6 WHERE game_id=$1", connection, transaction))
        {
            Add(save, gameId, (int)after.Status, after.Favorite, after.Version, Json(after), now);
            await save.ExecuteNonQueryAsync(ct);
        }
        var audit = Audit(actor, "GamePlayed", "Game", gameId, before, after, now);
        await using var auditCommand = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction);
        Add(auditCommand, audit.Id, Json(audit), now);
        await auditCommand.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return after;
    }

    public Task<IReadOnlyList<RecentlyPlayedGame>> ListRecentlyPlayedGamesAsync(int limit, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, 12);
        return ListJsonAsync<RecentlyPlayedGame>($"""
            SELECT jsonb_build_object('game',g.data,'state',gus.data)
            FROM game_user_states gus
            JOIN games g ON g.id=gus.game_id
            WHERE gus.data->>'lastPlayedAt' IS NOT NULL AND {CatalogVisibility.SqlPredicate()}
            ORDER BY (gus.data->>'lastPlayedAt')::timestamptz DESC,g.title
            LIMIT {limit}
            """, ct);
    }

    public Task<IReadOnlyList<GameRelation>> ListGameRelationsAsync(Guid gameId, CancellationToken ct) =>
        ListJsonAsync<GameRelation>("SELECT data FROM game_relations WHERE game_id=$1 ORDER BY kind,created_at", ct, gameId);

    public async Task<GameRelation> AddGameRelationAsync(Guid gameId, GameRelationInput input, string actor, CancellationToken ct)
    {
        await RequireGameAsync(gameId, ct); input = LibraryExperiencePolicy.Normalize(input);
        if (input.RelatedGameId is not null) await RequireGameAsync(input.RelatedGameId.Value, ct);
        if (input.RelatedGameId == gameId) throw new ArgumentException("A game cannot relate to itself.");
        if (input.ArtifactId is not null && await SingleJsonAsync<Artifact>("SELECT data FROM artifacts WHERE id=$1", input.ArtifactId.Value, ct) is null) throw new KeyNotFoundException("Artifact not found.");
        var relation = new GameRelation(Guid.NewGuid(), gameId, input.Kind, input.Title, input.RelatedGameId,
            input.ArtifactId, "Manual", actor, Confidence.Deterministic, true, DateTimeOffset.UtcNow);
        var audit = Audit(actor, "GameRelationAdded", "Game", gameId, null, relation, relation.CreatedAt);
        await ExecuteTransactionAsync(ct,
            ("INSERT INTO game_relations(id,game_id,kind,related_game_id,artifact_id,data,created_at) VALUES($1,$2,$3,$4,$5,$6,$7)", [relation.Id, gameId, (int)relation.Kind, DbValue(relation.RelatedGameId), DbValue(relation.ArtifactId), Json(relation), relation.CreatedAt]),
            ("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", [audit.Id, Json(audit), audit.CreatedAt]));
        return relation;
    }

    public async Task DeleteGameRelationAsync(Guid gameId, Guid relationId, string actor, CancellationToken ct)
    {
        var before = await SingleJsonAsync<GameRelation>("SELECT data FROM game_relations WHERE id=$1 AND game_id=$2", ct, relationId, gameId) ?? throw new KeyNotFoundException("Relationship not found.");
        if (!before.ManualLock) throw new ResourceConflictException("Provider relationships remain as provenance and cannot be deleted manually.");
        var audit = Audit(actor, "GameRelationDeleted", "Game", gameId, before, null, DateTimeOffset.UtcNow);
        await ExecuteTransactionAsync(ct,
            ("DELETE FROM game_relations WHERE id=$1 AND game_id=$2", [relationId, gameId]),
            ("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", [audit.Id, Json(audit), audit.CreatedAt]));
    }

    public Task<IReadOnlyList<GameMedia>> ListGameMediaAsync(Guid gameId, CancellationToken ct) =>
        ListJsonAsync<GameMedia>("SELECT data FROM game_media WHERE game_id=$1 ORDER BY kind,selected DESC,created_at", ct, gameId);

    public async Task<GameMedia> AddExternalGameMediaAsync(Guid gameId, GameMediaInput input, string actor, CancellationToken ct)
    {
        await RequireGameAsync(gameId, ct); input = LibraryExperiencePolicy.Normalize(input);
        if (input.Location is null) throw new ArgumentException("An external media location is required.");
        var selected = await SingleJsonAsync<GameMedia>("SELECT data FROM game_media WHERE game_id=$1 AND kind=$2 AND selected LIMIT 1", ct, gameId, (int)input.Kind) is null;
        var media = new GameMedia(Guid.NewGuid(), gameId, input.Kind, input.Title, "External",
            input.Provider, input.ExternalId, input.Location, null, null, null, false, selected, DateTimeOffset.UtcNow);
        await UpsertGameMediaAsync(media, ct);
        var audit = Audit(actor, "ExternalGameMediaAdded", "Game", gameId, null, media, media.CreatedAt);
        await ExecuteAsync("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", ct, audit.Id, Json(audit), audit.CreatedAt);
        return media;
    }

    public async Task UpsertGameMediaAsync(GameMedia media, CancellationToken ct)
    {
        await RequireGameAsync(media.GameId, ct);
        await using var connection = await dataSource.OpenConnectionAsync(ct); await using var transaction = await connection.BeginTransactionAsync(ct);
        if (media.Selected)
        {
            await using var deselect = new NpgsqlCommand("UPDATE game_media SET selected=false,data=jsonb_set(data,'{selected}','false'::jsonb),updated_at=now() WHERE game_id=$1 AND kind=$2 AND id<>$3 AND selected", connection, transaction);
            Add(deselect, media.GameId, (int)media.Kind, media.Id); await deselect.ExecuteNonQueryAsync(ct);
        }
        await using var upsert = new NpgsqlCommand("INSERT INTO game_media(id,game_id,kind,app_owned,selected,data,created_at) VALUES($1,$2,$3,$4,$5,$6,$7) ON CONFLICT(id) DO UPDATE SET selected=excluded.selected,data=excluded.data,updated_at=now()", connection, transaction);
        Add(upsert, media.Id, media.GameId, (int)media.Kind, media.AppOwned, media.Selected, Json(media), media.CreatedAt);
        await upsert.ExecuteNonQueryAsync(ct); await transaction.CommitAsync(ct);
    }

    public Task<GameMedia?> GetGameMediaAsync(Guid mediaId, CancellationToken ct) =>
        SingleJsonAsync<GameMedia>("SELECT data FROM game_media WHERE id=$1", mediaId, ct);

    public async Task DeleteGameMediaAsync(Guid gameId, Guid mediaId, string actor, CancellationToken ct)
    {
        var before = await SingleJsonAsync<GameMedia>("SELECT data FROM game_media WHERE id=$1 AND game_id=$2", ct, mediaId, gameId) ?? throw new KeyNotFoundException("Media not found.");
        var audit = Audit(actor, "GameMediaDeleted", "Game", gameId, before, null, DateTimeOffset.UtcNow);
        await ExecuteTransactionAsync(ct,
            ("DELETE FROM game_media WHERE id=$1 AND game_id=$2", [mediaId, gameId]),
            ("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", [audit.Id, Json(audit), audit.CreatedAt]));
    }

    public Task<GameAchievementProgress?> GetAchievementProgressAsync(Guid gameId, CancellationToken ct) =>
        SingleJsonAsync<GameAchievementProgress>("SELECT data FROM game_achievement_progress WHERE game_id=$1", gameId, ct);

    public async Task UpsertAchievementProgressAsync(GameAchievementProgress progress, CancellationToken ct) =>
        await ExecuteAsync("INSERT INTO game_achievement_progress(game_id,provider,data,updated_at) VALUES($1,$2,$3,$4) ON CONFLICT(game_id) DO UPDATE SET provider=excluded.provider,data=excluded.data,updated_at=excluded.updated_at", ct,
            progress.GameId, progress.Provider, Json(progress), progress.UpdatedAt);

    public Task<IReadOnlyList<PlatformDefinition>> ListPlatformDefinitionsAsync(CancellationToken ct) =>
        ListJsonAsync<PlatformDefinition>("SELECT data FROM platform_definitions ORDER BY custom DESC,lower(data->>'category'),lower(data->>'name')", ct);

    public async Task<PlatformDefinition> CreatePlatformDefinitionAsync(PlatformDefinitionInput input, string actor, CancellationToken ct)
    {
        input = LibraryExperiencePolicy.Normalize(input);
        var definition = new PlatformDefinition(input.Id, input.Name, input.Category, input.Aliases,
            true, true, input.Enabled, DateTimeOffset.UtcNow);
        var audit = Audit(actor, "CustomPlatformCreated", "PlatformDefinition", Guid.Empty, null, definition, definition.UpdatedAt);
        try
        {
            await ExecuteTransactionAsync(ct,
                ("INSERT INTO platform_definitions(id,custom,enabled,version,data,updated_at) VALUES($1,true,$2,1,$3,$4)", [definition.Id, definition.Enabled, Json(definition), definition.UpdatedAt]),
                ("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", [audit.Id, Json(audit), audit.CreatedAt]));
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ResourceConflictException("A platform with this id already exists.");
        }
        return definition;
    }

    public async Task<PlatformDefinition> UpdatePlatformDefinitionAsync(string id, PlatformDefinitionInput input, long expectedVersion, string actor, CancellationToken ct)
    {
        input = LibraryExperiencePolicy.Normalize(input);
        if (!string.Equals(id, input.Id, StringComparison.Ordinal)) throw new ArgumentException("A platform id cannot be changed.");
        var before = await SinglePlatformAsync(id, ct) ?? throw new KeyNotFoundException("Platform not found.");
        if (!before.Custom) throw new ResourceConflictException("Built-in platform definitions are immutable; create a custom alias instead.");
        if (before.Version != expectedVersion) throw new ConcurrencyException("The platform changed after it was loaded.");
        var after = before with { Name = input.Name, Category = input.Category, Aliases = input.Aliases, Enabled = input.Enabled, UpdatedAt = DateTimeOffset.UtcNow, Version = before.Version + 1 };
        var audit = Audit(actor, "CustomPlatformUpdated", "PlatformDefinition", Guid.Empty, before, after, after.UpdatedAt);
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("UPDATE platform_definitions SET enabled=$2,version=$3,data=$4,updated_at=$5 WHERE id=$1 AND version=$6", connection, transaction);
        Add(command, id, after.Enabled, after.Version, Json(after), after.UpdatedAt, expectedVersion);
        if (await command.ExecuteNonQueryAsync(ct) != 1) throw new ConcurrencyException("The platform changed while it was being saved.");
        await using var auditCommand = new NpgsqlCommand("INSERT INTO audit_events(id,data,created_at) VALUES($1,$2,$3)", connection, transaction);
        Add(auditCommand, audit.Id, Json(audit), audit.CreatedAt);
        await auditCommand.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return after;
    }

    private async Task<PlatformDefinition?> SinglePlatformAsync(string id, CancellationToken ct)
    {
        await using var command = dataSource.CreateCommand("SELECT data FROM platform_definitions WHERE id=$1"); Add(command, id);
        var value = await command.ExecuteScalarAsync(ct);
        return value is null or DBNull ? null : Deserialize<PlatformDefinition>((string)value);
    }

    private async Task RequireGameAsync(Guid gameId, CancellationToken ct)
    {
        if (await SingleJsonAsync<Game>("SELECT data FROM games WHERE id=$1", gameId, ct) is null)
            throw new KeyNotFoundException("Game not found.");
    }

    private static AuditEvent Audit(string actor, string action, string entityType,
        Guid entityId, object? before, object? after, DateTimeOffset at) =>
        new(Guid.NewGuid(), actor, action, entityType, entityId,
            before is null ? null : System.Text.Json.JsonSerializer.Serialize(before, before.GetType(), JsonOptions),
            after is null ? null : System.Text.Json.JsonSerializer.Serialize(after, after.GetType(), JsonOptions),
            Guid.NewGuid(), at);
}
