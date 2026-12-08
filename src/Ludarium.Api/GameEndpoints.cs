using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;
using Ludarium.Api;
using Yarp.ReverseProxy.Forwarder;

namespace Ludarium.Api;

/// <summary>Games, wishlist, platforms, metadata providers, collections, tags and game data.</summary>
internal static class GameEndpoints
{
    public static void MapGameEndpoints(this RouteGroupBuilder api, WebApplication app)
    {
        api.MapGet("/games", (string? q, string? platform, string? sort, bool? favorite, GamePlayStatus? status,
            Guid? collectionId, string? tag, int? minimumRating, bool? playable, int? page, int? pageSize,
            ILudariumStore store, CancellationToken ct) =>
            store.SearchGamesAsync(new GameQuery
            {
                Search = q,
                Platform = platform,
                Sort = sort,
                Favorite = favorite,
                Status = status,
                CollectionId = collectionId,
                Tag = tag,
                MinimumRating = minimumRating,
                PlayableOnly = playable ?? false,
                Page = page ?? 1,
                PageSize = pageSize ?? 50
            }, ct));
        api.MapGet("/games/{id:guid}", async (Guid id, ILudariumStore store, CancellationToken ct) =>
            await store.GetGameAsync(id, ct) is { } game ? Results.Ok(game) : Results.NotFound());
        api.MapGet("/games/recently-played", (int? limit, ILibraryExperienceStore store, CancellationToken ct) =>
            store.ListRecentlyPlayedGamesAsync(limit ?? 6, ct));
        api.MapGet("/wishlist", (string? q, string? platform, WishlistPriority? priority, WishlistStatus? status, string? sort, int? page, int? pageSize, ILudariumStore store, CancellationToken ct) =>
            store.SearchWishlistAsync(q, platform, priority, status, sort, page ?? 1, pageSize ?? 50, ct));
        api.MapGet("/wishlist/summary", (ILudariumStore store, CancellationToken ct) => store.GetWishlistSummaryAsync(ct));
        api.MapGet("/wishlist/discover", (string q, IGameDiscoveryService discovery, CancellationToken ct) => discovery.SearchAsync(q, ct));
        api.MapPost("/wishlist", async (WishlistInput request, ILudariumStore store, CancellationToken ct) =>
        {
            try { var item = await store.CreateWishlistItemAsync(request, "local-admin", ct); return Results.Created($"/api/v1/wishlist/{item.Id}", item); }
            catch (ResourceConflictException ex) { return ApiProblem.Conflict(ex.Message); }
            catch (ArgumentException ex) { return ApiProblem.BadRequest(ex.Message); }
        });
        api.MapPut("/wishlist/{id:guid}", async (Guid id, UpdateWishlistItem request, ILudariumStore store, CancellationToken ct) =>
        {
            try { return Results.Ok(await store.UpdateWishlistItemAsync(id, request.Item, request.ExpectedVersion, "local-admin", ct)); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (ResourceConflictException ex) { return ApiProblem.Conflict(ex.Message); }
            catch (ConcurrencyException ex) { return ApiProblem.Conflict(ex.Message); }
            catch (ArgumentException ex) { return ApiProblem.BadRequest(ex.Message); }
        });
        api.MapGet("/wishlist/{id:guid}/artwork", async (Guid id, GameArtworkStore artwork, CancellationToken ct) => await artwork.OpenAsync(id, ct) is { } stored ? Results.Stream(stored.Content, stored.ContentType) : Results.NoContent());
        api.MapPut("/wishlist/{id:guid}/artwork", async (Guid id, HttpRequest request, GameArtworkStore artwork, CancellationToken ct) =>
        {
            try
            {
                var store = request.HttpContext.RequestServices.GetRequiredService<ILudariumStore>();
                var exists = (await store.SearchWishlistAsync(null, null, null, null, null, 1, 10_000, ct)).Items.Any(item => item.Id == id);
                if (!exists) return Results.NotFound();
                return Results.Ok(new { contentType = await artwork.SaveAsync(id, request.Body, request.ContentLength, ct) });
            }
            catch (ArtworkValidationException ex) { return ApiProblem.BadRequest(ex.Message); }
        });
        api.MapDelete("/wishlist/{id:guid}/artwork", (Guid id, GameArtworkStore artwork) => artwork.Delete(id) ? Results.NoContent() : Results.NotFound());
        api.MapGet("/wishlist/export", async (string? format, ILudariumStore store, CancellationToken ct) =>
        {
            var items = (await store.SearchWishlistAsync(null, null, null, null, "title", 1, 10000, ct)).Items;
            if (format?.Equals("csv", StringComparison.OrdinalIgnoreCase) == true)
            {
                static string Csv(string? value) => $"\"{(value ?? "").Replace("\"", "\"\"")}\"";
                var lines = items.Select(x => $"{Csv(x.Title)},{Csv(x.Platform)},{Csv(x.Status.ToString())},{Csv(x.Priority.ToString())},{x.DesiredPrice?.ToString(System.Globalization.CultureInfo.InvariantCulture)},{x.CurrentPrice?.ToString(System.Globalization.CultureInfo.InvariantCulture)},{Csv(x.Currency)},{Csv(x.StoreName)},{Csv(x.Edition)},{Csv(x.Region)},{Csv(x.Notes)}")
                    .Prepend("title,platform,status,priority,desiredPrice,currentPrice,currency,store,edition,region,notes");
                return Results.Text(string.Join('\n', lines), "text/csv");
            }
            return Results.Json(items);
        });
        api.MapPost("/wishlist/import", async (string? format, HttpRequest request, ILudariumStore store, CancellationToken ct) =>
        {
            const int maximumCharacters = 1_000_000;
            if (request.ContentLength is > maximumCharacters) return Results.Problem(title: "Wishlist import is too large", detail: "Text imports are limited to 1 MB.", statusCode: 413);
            using var reader = new StreamReader(request.Body);
            var buffer = new char[8192]; var imported = new System.Text.StringBuilder();
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maximumCharacters + 1 - imported.Length)), ct);
                if (read == 0) break;
                imported.Append(buffer, 0, read);
                if (imported.Length > maximumCharacters) return Results.Problem(title: "Wishlist import is too large", detail: "Text imports are limited to 1 MB.", statusCode: 413);
            }
            var parsed = Program.ParseWishlistImport(imported.ToString(), format ?? request.ContentType);
            var created = 0; var skipped = 0;
            foreach (var item in parsed.Take(1000))
            {
                try { await store.CreateWishlistItemAsync(item, "wishlist-import", ct); created++; }
                catch (ResourceConflictException) { skipped++; }
            }
            return Results.Ok(new { created, skipped, truncated = parsed.Count > 1000 });
        });
        api.MapDelete("/wishlist/{id:guid}", async (Guid id, long expectedVersion, ILudariumStore store, GameArtworkStore artwork, CancellationToken ct) =>
        {
            try { await store.DeleteWishlistItemAsync(id, expectedVersion, "local-admin", ct); artwork.Delete(id); return Results.NoContent(); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (ConcurrencyException ex) { return ApiProblem.Conflict(ex.Message); }
        });
        api.MapGet("/platforms", (ILudariumStore store, CancellationToken ct) => store.ListPlatformsAsync(ct));
        api.MapGet("/platform-definitions", (ILibraryExperienceStore store, CancellationToken ct) => store.ListPlatformDefinitionsAsync(ct));
        api.MapPost("/platform-definitions", async (PlatformDefinitionInput request, ILibraryExperienceStore store, CancellationToken ct) =>
        {
            var created = await store.CreatePlatformDefinitionAsync(request, "local-admin", ct);
            return Results.Created($"/api/v1/platform-definitions/{created.Id}", created);
        });
        api.MapPut("/platform-definitions/{id}", (string id, UpdatePlatformDefinition request, ILibraryExperienceStore store, CancellationToken ct) =>
            store.UpdatePlatformDefinitionAsync(id, request.Platform, request.ExpectedVersion, "local-admin", ct));
        api.MapGet("/metadata/providers", (IGameProviderHub providers) => Results.Ok(providers.DescribeProviders()));
        api.MapPost("/metadata/providers/{providerId}/validate", (string providerId, IGameProviderHub providers,
            CancellationToken ct) => providers.ValidateAsync(providerId, ct));

        api.MapGet("/collections", (ILibraryExperienceStore store, CancellationToken ct) => store.ListCollectionsAsync(ct));
        api.MapGet("/collections/{id:guid}", async (Guid id, ILibraryExperienceStore store, CancellationToken ct) =>
            await store.GetCollectionAsync(id, ct) is { } collection ? Results.Ok(collection) : Results.NotFound());
        api.MapPost("/collections", async (GameCollectionInput request, ILibraryExperienceStore store, CancellationToken ct) =>
        {
            var created = await store.CreateCollectionAsync(request, "local-admin", ct);
            return Results.Created($"/api/v1/collections/{created.Id}", created);
        });
        api.MapPut("/collections/{id:guid}", (Guid id, UpdateGameGroup request, ILibraryExperienceStore store, CancellationToken ct) =>
            store.UpdateCollectionAsync(id, request.Collection, request.ExpectedVersion, "local-admin", ct));
        api.MapDelete("/collections/{id:guid}", async (Guid id, long expectedVersion, ILibraryExperienceStore store, CancellationToken ct) =>
        {
            await store.DeleteCollectionAsync(id, expectedVersion, "local-admin", ct);
            return Results.NoContent();
        });
        api.MapGet("/collections/{id:guid}/games", (Guid id, int? page, int? pageSize, ILibraryExperienceStore store, CancellationToken ct) =>
            store.SearchCollectionGamesAsync(id, page ?? 1, pageSize ?? 50, ct));
        api.MapPost("/collections/{id:guid}/games", async (Guid id, CollectionGame request, ILibraryExperienceStore store, CancellationToken ct) =>
        {
            await store.AddCollectionGameAsync(id, request.GameId, "local-admin", ct);
            return Results.NoContent();
        });
        api.MapDelete("/collections/{id:guid}/games/{gameId:guid}", async (Guid id, Guid gameId, ILibraryExperienceStore store, CancellationToken ct) =>
        {
            await store.RemoveCollectionGameAsync(id, gameId, "local-admin", ct);
            return Results.NoContent();
        });
        api.MapGet("/tags", (ILibraryExperienceStore store, CancellationToken ct) => store.ListTagsAsync(ct));
        api.MapPost("/games", async (CreateGame request, ILudariumStore store, CancellationToken ct) => Results.Created("/api/v1/games", await store.CreateGameAsync(request.Title, "local-admin", ct)));
        api.MapPatch("/games/{id:guid}", async (Guid id, UpdateGame request, ILudariumStore store, CancellationToken ct) =>
        {
            try { return Results.Ok(await store.UpdateGameAsync(id, request.Title, request.ExpectedVersion, "local-admin", ct)); }
            catch (ConcurrencyException ex) { return ApiProblem.Conflict(ex.Message, "The game changed"); }
        });
        api.MapDelete("/games/{id:guid}", async (Guid id, long expectedVersion, ILudariumStore store,
            GameMediaStore mediaFiles, GameArtworkStore artworkFiles, GameDataVaultFileStore vaultFiles,
            CancellationToken ct) =>
        {
            var deleted = await store.DeleteGameAsync(id, expectedVersion, "local-admin", ct);
            foreach (var media in deleted.Media) mediaFiles.Delete(media);
            vaultFiles.Delete(deleted.DataRevisions);
            artworkFiles.DeleteAll(id);
            return Results.NoContent();
        });
        api.MapGet("/games/{id:guid}/claims", (Guid id, ILudariumStore store, CancellationToken ct) => store.ListClaimsAsync("Game", id, ct));
        api.MapGet("/games/{id:guid}/tags", (Guid id, ILibraryExperienceStore store, CancellationToken ct) => store.ListGameTagsAsync(id, ct));
        api.MapPost("/games/{id:guid}/tags", (Guid id, TagInput request, ILibraryExperienceStore store, CancellationToken ct) =>
            store.AddGameTagAsync(id, request.Name, "local-admin", ct));
        api.MapDelete("/games/{id:guid}/tags/{tagId:guid}", async (Guid id, Guid tagId, ILibraryExperienceStore store, CancellationToken ct) =>
        {
            await store.DeleteGameTagAsync(id, tagId, "local-admin", ct);
            return Results.NoContent();
        });
        api.MapGet("/games/{id:guid}/state", (Guid id, ILibraryExperienceStore store, CancellationToken ct) => store.GetGameUserStateAsync(id, ct));
        api.MapPut("/games/{id:guid}/state", (Guid id, UpdateGameUserState request, ILibraryExperienceStore store, CancellationToken ct) =>
            store.SaveGameUserStateAsync(id, request.State, request.ExpectedVersion, "local-admin", ct));
        api.MapGet("/games/{id:guid}/relations", (Guid id, ILibraryExperienceStore store, CancellationToken ct) => store.ListGameRelationsAsync(id, ct));
        api.MapPost("/games/{id:guid}/relations", (Guid id, GameRelationInput request, ILibraryExperienceStore store, CancellationToken ct) =>
            store.AddGameRelationAsync(id, request, "local-admin", ct));
        api.MapDelete("/games/{id:guid}/relations/{relationId:guid}", async (Guid id, Guid relationId, ILibraryExperienceStore store, CancellationToken ct) =>
        {
            await store.DeleteGameRelationAsync(id, relationId, "local-admin", ct);
            return Results.NoContent();
        });
        api.MapGet("/games/{id:guid}/media", (Guid id, ILibraryExperienceStore store, CancellationToken ct) => store.ListGameMediaAsync(id, ct));
        api.MapPost("/games/{id:guid}/media/external", (Guid id, GameMediaInput request, ILibraryExperienceStore store, CancellationToken ct) =>
            store.AddExternalGameMediaAsync(id, request, "local-admin", ct));
        api.MapPut("/games/{id:guid}/media/{mediaId:guid}", async (Guid id, Guid mediaId, GameMediaKind kind, string title,
            HttpRequest request, GameMediaStore mediaStore, ILibraryExperienceStore store, CancellationToken ct) =>
        {
            var uploaded = await mediaStore.SaveAsync(id, mediaId, kind, title, request.Body, request.ContentLength, ct);
            var existing = await store.ListGameMediaAsync(id, ct);
            uploaded = uploaded with { Selected = existing.All(item => item.Kind != kind || !item.Selected) };
            try { await store.UpsertGameMediaAsync(uploaded, ct); }
            catch { mediaStore.Delete(uploaded); throw; }
            return Results.Created($"/api/v1/games/{id}/media/{mediaId}", uploaded);
        });
        api.MapGet("/games/{id:guid}/media/{mediaId:guid}/content", async (Guid id, Guid mediaId,
            ILibraryExperienceStore store, GameMediaStore mediaStore, CancellationToken ct) =>
        {
            var media = await store.GetGameMediaAsync(mediaId, ct);
            if (media is null || media.GameId != id) return Results.NotFound();
            if (await mediaStore.OpenAsync(media, ct) is not { } stored) return Results.NotFound();
            return Results.Stream(stored.Content, stored.ContentType, enableRangeProcessing: true,
                entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{media.Sha256}\""));
        });
        api.MapDelete("/games/{id:guid}/media/{mediaId:guid}", async (Guid id, Guid mediaId,
            ILibraryExperienceStore store, GameMediaStore mediaStore, CancellationToken ct) =>
        {
            var media = await store.GetGameMediaAsync(mediaId, ct);
            if (media is null || media.GameId != id) return Results.NotFound();
            await store.DeleteGameMediaAsync(id, mediaId, "local-admin", ct);
            mediaStore.Delete(media);
            return Results.NoContent();
        });
        api.MapGet("/games/{id:guid}/achievements", async (Guid id, ILibraryExperienceStore store, CancellationToken ct) =>
            await store.GetAchievementProgressAsync(id, ct) is { } progress ? Results.Ok(progress) : Results.NoContent());
        api.MapGet("/game-data/summary", (IGameDataVaultStore store, CancellationToken ct) =>
            store.GetGameDataSummaryAsync(null, ct));
        api.MapGet("/games/{id:guid}/data", (Guid id, IGameDataVaultStore store, CancellationToken ct) =>
            store.ListGameDataAsync(id, ct));
        api.MapGet("/games/{id:guid}/data/summary", (Guid id, IGameDataVaultStore store, CancellationToken ct) =>
            store.GetGameDataSummaryAsync(id, ct));
        api.MapGet("/games/{id:guid}/data/{entryId:guid}/revisions", async (Guid id, Guid entryId,
            int? page, int? pageSize, IGameDataVaultStore store, CancellationToken ct) =>
        {
            var entry = await store.GetGameDataAsync(entryId, ct);
            return entry is null || entry.Entry.GameId != id
                ? Results.NotFound()
                : Results.Ok(await store.ListGameDataRevisionsAsync(entryId, page ?? 1, pageSize ?? 25, ct));
        });
        api.MapPut("/games/{id:guid}/data/{entryId:guid}/revisions/{revisionId:guid}", async (
            Guid id, Guid entryId, Guid revisionId, HttpRequest request,
            IGameDataVaultStore store, GameDataVaultFileStore files, CancellationToken ct) =>
        {
            var existing = await store.GetGameDataRevisionAsync(revisionId, ct);
            GameDataItem? existingEntry = null;
            if (existing is not null)
            {
                existingEntry = await store.GetGameDataAsync(existing.EntryId, ct);
                if (existing.EntryId != entryId || existingEntry?.Entry.GameId != id)
                    return ApiProblem.Conflict("The revision id is already in use.");
            }
            var metadata = UploadGameData.Parse(request.Headers);
            var uploaded = await files.SaveAsync(id, entryId, revisionId, metadata.FileName, request.Body,
                request.ContentLength, "local-admin", ct);
            if (existing is not null)
            {
                if (existing.Length != uploaded.Length ||
                    !existing.Sha256.Equals(uploaded.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    files.Delete(uploaded);
                    throw new ResourceConflictException("The revision id is already used by different content.");
                }
                return Results.Ok(existingEntry);
            }
            try
            {
                var saved = await store.SaveGameDataRevisionAsync(id, entryId,
                    new(metadata.Kind, metadata.Name, metadata.Emulator, metadata.Device, metadata.Notes),
                    metadata.ExpectedVersion, uploaded, "local-admin", ct);
                if (saved.CurrentRevision.Id != uploaded.Id) files.Delete(uploaded);
                return Results.Created($"/api/v1/games/{id}/data/{entryId}", saved);
            }
            catch
            {
                files.Delete(uploaded);
                throw;
            }
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(GameDataVaultFileStore.MaximumBytes));
        api.MapPut("/games/{id:guid}/data/{entryId:guid}", (Guid id, Guid entryId,
            UpdateGameData request, IGameDataVaultStore store, CancellationToken ct) =>
            store.UpdateGameDataAsync(id, entryId, request.Metadata, request.ExpectedVersion, "local-admin", ct));
        api.MapGet("/games/{id:guid}/data/{entryId:guid}/revisions/{revisionId:guid}/content", async (
            Guid id, Guid entryId, Guid revisionId, HttpContext context, IGameDataVaultStore store,
            GameDataVaultFileStore files, CancellationToken ct) =>
        {
            var entry = await store.GetGameDataAsync(entryId, ct);
            var revision = await store.GetGameDataRevisionAsync(revisionId, ct);
            if (entry is null || entry.Entry.GameId != id || revision is null || revision.EntryId != entryId)
                return Results.NotFound();
            if (await files.OpenAsync(revision, ct) is not { } stored) return Results.NotFound();
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Stream(stored.Content, "application/octet-stream", revision.FileName,
                entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{revision.Sha256}\""),
                enableRangeProcessing: true);
        });
        api.MapDelete("/games/{id:guid}/data/{entryId:guid}", async (Guid id, Guid entryId,
            long expectedVersion, IGameDataVaultStore store, GameDataVaultFileStore files, CancellationToken ct) =>
        {
            var revisions = await store.DeleteGameDataAsync(id, entryId, expectedVersion, "local-admin", ct);
            files.Delete(revisions);
            return Results.NoContent();
        });
        api.MapGet("/games/{id:guid}/emulator-settings", async (Guid id, ILudariumStore store, IBrowserPlayStore play,
            IEmulatorSettingsStore settings, CancellationToken ct) =>
        {
            if (await store.GetGameAsync(id, ct) is null) return Results.NotFound();
            return Results.Ok(await GameEmulatorSettingsAsync(id, play, settings, ct));
        });
        api.MapPut("/games/{id:guid}/emulator-settings", async (Guid id, UpdateEmulatorSettings request, ILudariumStore store,
            IBrowserPlayStore play, IEmulatorSettingsStore settings, CancellationToken ct) =>
        {
            if (await store.GetGameAsync(id, ct) is null) return Results.NotFound();
            if (EmulatorSettingsPolicy.Validate(request.Values) is { } invalid) return ApiProblem.BadRequest(invalid);
            try { await settings.SaveGameEmulatorSettingsAsync(id, request.Values, request.ExpectedVersion, "local-admin", ct); }
            catch (ConcurrencyException exception) { return ApiProblem.Conflict(exception.Message, "Settings changed"); }
            return Results.Ok(await GameEmulatorSettingsAsync(id, play, settings, ct));
        });
        api.MapGet("/games/{id:guid}/play-capability", (Guid id, IBrowserPlayService service, CancellationToken ct) =>
            service.GetCapabilityAsync(id, ct));
        api.MapGet("/games/play-capabilities", async (string? ids, IBrowserPlayService service, CancellationToken ct) =>
        {
            var requested = (ids ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (requested.Length is 0 or > 50 || requested.Any(value => !Guid.TryParse(value, out _)))
                return ApiProblem.BadRequest("Supply between 1 and 50 valid game ids.");
            var gameIds = requested.Select(Guid.Parse).Distinct().ToArray();
            // Each capability check reads the database and may probe archives on disk; a bounded fan-out keeps
            // one 50-game request from claiming most of the connection pool. Results keep the request order.
            var capabilities = new BrowserPlayCapability[gameIds.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, gameIds.Length),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (index, token) => capabilities[index] = await service.GetCapabilityAsync(gameIds[index], token));
            return Results.Ok(capabilities);
        });
    }

    private static async Task<GameEmulatorSettings> GameEmulatorSettingsAsync(Guid id, IBrowserPlayStore play,
        IEmulatorSettingsStore settings, CancellationToken ct)
    {
        var platform = (await play.GetBrowserPlayCandidateAsync(id, ct))?.Platform;
        var game = await settings.GetGameEmulatorSettingsAsync(id, ct);
        var platforms = await settings.ListPlatformEmulatorSettingsAsync(ct);
        var inherited = platform is null ? null : platforms.GetValueOrDefault(platform)?.Values;
        return new(id, platform, EmulatorSettingsPolicy.IsConfigurable(platform), game.Values,
            inherited ?? new Dictionary<string, string>(), game.Version);
    }
}
