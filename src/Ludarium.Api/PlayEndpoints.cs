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

/// <summary>Firmware, browser play sessions and per-game artwork.</summary>
internal static class PlayEndpoints
{
    public static void MapPlayEndpoints(this RouteGroupBuilder api, WebApplication app)
    {
        api.MapGet("/firmware", async (IFirmwareStore store, CancellationToken ct) =>
        {
            var assets = await store.ListFirmwareAssetsAsync(ct);
            return Results.Ok(FirmwarePolicy.Describe().Select(requirement => new
            {
                requirement.Platform,
                requirement.Slot,
                requirement.Kind,
                requirement.Label,
                requirement.RuntimeState,
                requirement.BrowserDelivery,
                requirement.MaximumBytes,
                extensions = requirement.Extensions.Order().ToArray(),
                asset = assets.FirstOrDefault(asset => asset.Selected && asset.Platform == requirement.Platform && asset.Slot == requirement.Slot) is { } selected
                    ? EndpointHelpers.FirmwareDto(selected) : null
            }));
        });
        api.MapPut("/firmware/{platform}/{slot}", async (string platform, string slot, HttpRequest request,
            IFirmwareStore store, FirmwareVaultFileStore files, SwitchRuntimeProvisioner switchRuntime, CancellationToken ct) =>
        {
            var requirement = FirmwarePolicy.Get(platform, slot);
            if (!request.Headers.TryGetValue("X-Ludarium-Filename", out var names) || names.Count != 1)
                throw new FirmwareValidationException("The X-Ludarium-Filename header is required.");
            var previous = await store.GetSelectedFirmwareAssetAsync(requirement.Platform, requirement.Slot, ct);
            var uploaded = await files.SaveAsync(requirement, Guid.NewGuid(), names[0]!, request.Body, request.ContentLength, ct);
            try { await store.SaveFirmwareAssetAsync(uploaded, "local-admin", ct); }
            catch { files.Delete(uploaded); throw; }
            await switchRuntime.ProvisionAsync(uploaded, files, ct);
            if (previous is not null) files.Delete(previous);
            return Results.Ok(EndpointHelpers.FirmwareDto(uploaded));
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());
        api.MapDelete("/firmware/{id:guid}", async (Guid id, long expectedVersion, IFirmwareStore store,
            FirmwareVaultFileStore files, SwitchRuntimeProvisioner switchRuntime, CancellationToken ct) =>
        {
            var removed = await store.DeleteFirmwareAssetAsync(id, expectedVersion, "local-admin", ct);
            foreach (var asset in removed) { switchRuntime.Remove(asset); files.Delete(asset); }
            return Results.NoContent();
        });
        api.MapPost("/games/{id:guid}/play-sessions", async (Guid id, IBrowserPlayService service,
            ILibraryExperienceStore experience, CancellationToken ct) =>
        {
            var launch = await service.StartAsync(id, "local-admin", ct);
            try { await experience.RecordGamePlayedAsync(id, "local-admin", ct); }
            catch (Exception exception) { app.Logger.LogWarning(exception, "Could not record browser play history for game {GameId}", id); }
            return Results.Created($"/api/v1/play-sessions/{launch.Session.Id}", launch.Session);
        });
        api.MapGet("/play-sessions/{id:guid}", async (Guid id, IBrowserPlayService service, CancellationToken ct) =>
            await service.GetSessionAsync(id, ct) is { } session ? Results.Ok(session) : Results.NotFound());
        api.MapGet("/play-sessions/{id:guid}/content", async (Guid id, string? token, HttpContext context,
            IBrowserPlayService service, CancellationToken ct) =>
        {
            if (await service.OpenContentAsync(id, token ?? string.Empty, ct) is not { } source)
                return Results.NotFound();
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            return Results.Stream(source.Content, "application/octet-stream", source.FileName,
                entityTag: string.IsNullOrWhiteSpace(source.Sha256) ? null :
                    new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{source.Sha256}\""),
                enableRangeProcessing: true);
        });
        api.MapGet("/play-sessions/{id:guid}/firmware", async (Guid id, string? token, HttpContext context,
            IBrowserPlayService service, CancellationToken ct) =>
        {
            if (await service.OpenFirmwareAsync(id, token ?? string.Empty, ct) is not { } firmware)
                return Results.NotFound();
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            return Results.Stream(firmware.Content, "application/octet-stream",
                entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{firmware.Sha256}\""),
                enableRangeProcessing: true);
        });
        api.MapGet("/play-sessions/{id:guid}/settings", async (Guid id, string? token,
            IBrowserPlayService service, IEmulatorSettingsStore settings, CancellationToken ct) =>
        {
            var session = await service.AuthorizeAsync(id, token ?? string.Empty, ct);
            if (session is null) return Results.NotFound();
            if (!EmulatorSettingsPolicy.IsConfigurable(session.Platform))
                return Results.Ok(new PlaySessionSettings(new Dictionary<string, string>()));
            var platforms = await settings.ListPlatformEmulatorSettingsAsync(ct);
            var platform = platforms.GetValueOrDefault(session.Platform)?.Values ?? new Dictionary<string, string>();
            var game = await settings.GetGameEmulatorSettingsAsync(session.GameId, ct);
            return Results.Ok(new PlaySessionSettings(EmulatorSettingsPolicy.Effective(platform, game.Values)));
        });
        api.MapGet("/play-sessions/{id:guid}/cheats", async (Guid id, string? token,
            IBrowserPlayService service, ILudariumStore store, GameCheatCatalog cheats, CancellationToken ct) =>
        {
            var session = await service.AuthorizeAsync(id, token ?? string.Empty, ct);
            if (session is null) return Results.NotFound();
            var game = await store.GetGameAsync(session.GameId, ct);
            if (game is null) return Results.NotFound();
            var result = await cheats.FindAsync(game.Title, session.Platform, ct);
            return result.Available ? Results.Ok(result) : Results.NoContent();
        });
        api.MapGet("/play-sessions/{id:guid}/data/{kind}", async (Guid id, string kind, string? token,
            HttpContext context, IBrowserPlayService service, IGameDataVaultStore store,
            GameDataVaultFileStore files, CancellationToken ct) =>
        {
            var source = await service.AuthorizeSourceAsync(id, token ?? string.Empty, ct);
            if (source is null) return Results.NotFound();
            if (!BrowserGameDataPolicy.SupportsAutomaticRestore(source.Session.Core)) return Results.NoContent();
            if (!Enum.TryParse<GameDataKind>(kind, true, out var dataKind) || !Enum.IsDefined(dataKind))
                return ApiProblem.BadRequest("Only Save and SaveState data are accepted.");
            var session = source.Session;
            var entryId = BrowserGameDataPolicy.StableEntryId(session.GameId, session.Core, dataKind);
            var item = await store.GetGameDataAsync(entryId, ct);
            if (item is null || item.Entry.GameId != session.GameId || item.Entry.Kind != dataKind ||
                !string.Equals(item.Entry.Emulator, session.Core, StringComparison.OrdinalIgnoreCase))
                return Results.NoContent();
            if (!BrowserGameDataPolicy.Matches(item.CurrentRevision.SourceType, item.CurrentRevision.SourceId,
                    session, source.Details.Artifact))
                return Results.NoContent();
            var stored = await files.OpenAsync(item.CurrentRevision, ct);
            if (stored is null) return Results.NoContent();
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Stream(stored.Content, "application/octet-stream",
                entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{item.CurrentRevision.Sha256}\""),
                enableRangeProcessing: true);
        });
        api.MapPut("/play-sessions/{id:guid}/data/{kind}", async (Guid id, string kind, string? token,
            HttpRequest request, IBrowserPlayService service, IGameDataVaultStore store,
            GameDataVaultFileStore files, CancellationToken ct) =>
        {
            var source = await service.AuthorizeSourceAsync(id, token ?? string.Empty, ct);
            if (source is null) return Results.NotFound();
            var session = source.Session;
            if (!Enum.TryParse<GameDataKind>(kind, true, out var dataKind) || !Enum.IsDefined(dataKind))
                return ApiProblem.BadRequest("Only Save and SaveState data are accepted.");

            var entryId = BrowserGameDataPolicy.StableEntryId(session.GameId, session.Core, dataKind);
            var existing = await store.GetGameDataAsync(entryId, ct);
            if (existing is not null && existing.Entry.GameId != session.GameId) return Results.Conflict();
            var sourceType = "BrowserPlayerUnverified";
            var sourceId = session.Core;
            if (BrowserGameDataPolicy.SupportsAutomaticRestore(session.Core))
            {
                sourceType = BrowserGameDataPolicy.SourceType;
                sourceId = BrowserGameDataPolicy.EncodeBinding(source.Details.Artifact.Id,
                    source.Details.Artifact.Version, session.Core, source.Details.Artifact.Sha256);
            }
            var revisionId = Guid.NewGuid();
            var extension = dataKind == GameDataKind.Save ? ".srm" : ".state";
            var uploaded = await files.SaveAsync(session.GameId, entryId, revisionId,
                $"{session.Core}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}{extension}", request.Body,
                request.ContentLength, "browser-player", ct, sourceType, sourceId);
            try
            {
                var saved = await store.SaveGameDataRevisionAsync(session.GameId, entryId,
                    new(dataKind, $"Browser {dataKind}", session.Core, "browser", "Captured by Ludarium EmulatorJS."),
                    existing?.Entry.Version ?? 0, uploaded, "browser-player", ct);
                if (saved.CurrentRevision.Id != uploaded.Id) files.Delete(uploaded);
                return Results.Ok(new
                {
                    saved.Entry.Id,
                    saved.Entry.Version,
                    saved.Entry.RevisionCount,
                    saved.CurrentRevision.Sha256
                });
            }
            catch
            {
                files.Delete(uploaded);
                throw;
            }
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(GameDataVaultFileStore.MaximumBytes));
        api.MapDelete("/play-sessions/{id:guid}", async (Guid id, IBrowserPlayService service, CancellationToken ct) =>
        {
            await service.CancelAsync(id, "local-admin", ct);
            return Results.NoContent();
        });
        api.MapPut("/games/{id:guid}/metadata/{field}", async (Guid id, string field, UpdateGameMetadata request, ILudariumStore store, CancellationToken ct) =>
        {
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "officialTitle", "alternateTitles", "description", "releaseDate", "developer", "publisher", "genre", "players", "region", "franchise", "edition" };
            if (!allowed.Contains(field) || string.IsNullOrWhiteSpace(request.Value)) return ApiProblem.BadRequest("Unsupported or empty metadata field.");
            var claim = new MetadataClaim(Guid.NewGuid(), "Game", id, field, request.Value.Trim(), "Manual", "local-admin", Confidence.Deterministic,
                [new Evidence("metadata.manual", field, "operator", "1", Confidence.Deterministic, DateTimeOffset.UtcNow)], true, DateTimeOffset.UtcNow);
            await store.AddClaimAsync(claim, ct); return Results.Ok(claim);
        });
        api.MapGet("/games/{id:guid}/artwork", async (Guid id, Guid? candidate, string? platform, GameArtworkStore artworkStore, ILudariumStore store, IReadOnlyLibraryFileSystem files, CancellationToken ct) =>
        {
            var selectedArtwork = candidate is null
                ? await store.GetSelectedGameArtworkAsync(id, ct, platform)
                : (await store.ListGameArtworkAsync(id, ct)).SingleOrDefault(item => item.Id == candidate);
            if (candidate is not null && selectedArtwork is null) return Results.NotFound();
            if (selectedArtwork is not null && (candidate is not null || ArtworkQuality.MatchesRetailProfile(selectedArtwork, platform)) &&
                await artworkStore.OpenAsync(id, ct, selectedArtwork.Id, fallbackToCurrent: false) is { } uploaded)
            {
                var entityTag = string.IsNullOrWhiteSpace(selectedArtwork.Sha256) ? null :
                    new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{selectedArtwork.Sha256}\"");
                return Results.Stream(uploaded.Content, uploaded.ContentType, enableRangeProcessing: true, entityTag: entityTag);
            }
            if (candidate is not null) return Results.NotFound();
            // Platform-filtered shelves never fall back to console menu tiles such as sce_sys/icon0 or
            // to a cover selected for another release of the same title.
            if (platform is not null) return Results.NoContent();
            var details = await store.GetGameArtworkAsync(id, ct);
            if (details is null) return Results.NoContent();
            if (details.Artifact.Size > 20 * 1024 * 1024) return Results.NotFound();
            var extension = Path.GetExtension(details.Artifact.RelativePath).ToLowerInvariant();
            var contentType = extension switch { ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".webp" => "image/webp", _ => null };
            if (contentType is null) return Results.NotFound();
            var stream = await files.OpenReadAsync(details.Library, details.Artifact.RelativePath, ct);
            return Results.Stream(stream, contentType, enableRangeProcessing: true);
        });
        api.MapGet("/games/{id:guid}/artwork-info", async (Guid id, string? platform, GameArtworkStore artworkStore, ILudariumStore store, CancellationToken ct) =>
        {
            var selected = await store.GetSelectedGameArtworkAsync(id, ct, platform);
            if (selected is not null && ArtworkQuality.MatchesRetailProfile(selected, platform) &&
                await artworkStore.OpenAsync(id, ct, selected.Id, fallbackToCurrent: false) is { } uploaded)
            {
                await uploaded.Content.DisposeAsync();
                return Results.Ok(new { source = selected.Source, contentType = uploaded.ContentType, uploaded.Length, selected.Platform });
            }
            if (platform is not null) return Results.Ok(new { source = "Generated", contentType = (string?)null, length = (long?)null, platform });
            var local = await store.GetGameArtworkAsync(id, ct);
            return Results.Ok(local is null
                ? new { source = "Generated", contentType = (string?)null, length = (long?)null }
                : new { source = "Library", contentType = (string?)Path.GetExtension(local.Artifact.RelativePath).ToLowerInvariant(), length = (long?)local.Artifact.Size });
        });
        api.MapPut("/games/{id:guid}/artwork", async (Guid id, string? platform, HttpRequest request, GameArtworkStore artworkStore, ILudariumStore store, CancellationToken ct) =>
        {
            try
            {
                var contentType = await artworkStore.SaveAsync(id, request.Body, request.ContentLength, ct);
                if (await artworkStore.DescribeAsync(id, "Uploaded", "operator-upload", Confidence.Deterministic, ct, platform) is { } artwork)
                    await store.UpsertGameArtworkAsync(artwork, ct);
                return Results.Ok(new { source = "Uploaded", contentType });
            }
            catch (ArtworkValidationException exception)
            {
                return Results.Problem(title: "Artwork was not accepted", detail: exception.Message, statusCode: 400);
            }
        });
        api.MapDelete("/games/{id:guid}/artwork", (Guid id, GameArtworkStore artworkStore) =>
            artworkStore.Delete(id) ? Results.NoContent() : Results.NotFound());
        api.MapGet("/games/{id:guid}/artwork-quality", async (Guid id, string? platform, ILudariumStore store, CancellationToken ct) =>
            await store.GetSelectedGameArtworkAsync(id, ct, platform) is { } artwork ? Results.Ok(artwork) : Results.NoContent());
        api.MapGet("/games/{id:guid}/artwork-candidates", async (Guid id, string? platform, ILudariumStore store, CancellationToken ct) =>
            (await store.ListGameArtworkAsync(id, ct)).Where(item => platform is null ||
                item.Platform?.Equals(platform, StringComparison.OrdinalIgnoreCase) == true ||
                item.Platform is null && item.Source.Equals("Uploaded", StringComparison.OrdinalIgnoreCase)));
        api.MapPost("/games/{id:guid}/artwork-candidates/{artworkId:guid}/select", async (Guid id, Guid artworkId, ILudariumStore store, CancellationToken ct) =>
        {
            try { await store.SelectGameArtworkAsync(id, artworkId, ct, operatorActor: "local-admin"); return Results.NoContent(); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
        });
    }
}
