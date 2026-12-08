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

/// <summary>Artwork review, jobs, releases, findings, catalogs, snapshots, events and exports.</summary>
internal static class OperationsEndpoints
{
    public static void MapOperationsEndpoints(this RouteGroupBuilder api, WebApplication app)
    {
        api.MapGet("/artwork/review", (int? offset, int? limit, ILudariumStore store, CancellationToken ct) =>
            store.ListArtworkNeedingReviewAsync(ct, offset ?? 0, limit ?? 1000));
        api.MapGet("/artwork/review-items", (int? offset, int? limit, ILudariumStore store, CancellationToken ct) =>
            store.ListArtworkReviewItemsAsync(ct, offset ?? 0, limit ?? 250));
        // On-demand refreshes deduplicate only against a run that is still queued or running; an hourly
        // idempotency key used to hand back an earlier failed or cancelled job, so nothing ran.
        api.MapPost("/games/artwork/enrich", async (ILudariumStore store, CancellationToken ct) =>
            Results.Accepted("/api/v1/jobs", await store.EnqueueJobUnlessActiveAsync("ArtworkEnrichment", "{}", ct)));
        api.MapGet("/jobs", (ILudariumStore store, CancellationToken ct) => store.ListJobsAsync(ct));
        api.MapGet("/providers", (ILudariumStore store, CancellationToken ct) => store.ListProviderSnapshotsAsync(ct));
        api.MapPost("/games/metadata/enrich", async (ILudariumStore store, CancellationToken ct) =>
            Results.Accepted("/api/v1/jobs", await store.EnqueueJobUnlessActiveAsync("MetadataEnrichment", "{}", ct)));
        api.MapPost("/jobs/{id:guid}/cancel", async (Guid id, ILudariumStore store, CancellationToken ct) => { await store.RequestJobCancellationAsync(id, ct); return Results.Accepted(); });
        api.MapPost("/jobs/{id:guid}/retry", async (Guid id, ILudariumStore store, CancellationToken ct) =>
        {
            try { return Results.Accepted("/api/v1/jobs", await store.RetryJobAsync(id, ct)); }
            catch (ConcurrencyException exception) { return ApiProblem.Conflict(exception.Message); }
        });
        // Scoping to the games actually on screen matters: the library used to load every release in the
        // catalog on each search, page and filter change purely to label its tiles.
        api.MapGet("/releases", async (Guid? gameId, string? ids, ILudariumStore store, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(ids)) return Results.Ok(await store.ListReleasesAsync(gameId, ct));
            var requested = ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (requested.Length > 200 || requested.Any(value => !Guid.TryParse(value, out _)))
                return ApiProblem.BadRequest("Supply at most 200 valid game ids.");
            return Results.Ok(await store.ListReleasesForGamesAsync(requested.Select(Guid.Parse).Distinct().ToArray(), ct));
        });
        api.MapPost("/releases", async (CreateRelease request, ILudariumStore store, CancellationToken ct) => Results.Created("/api/v1/releases", await store.CreateReleaseAsync(request.GameId, request.Title, request.Platform, request.Region, request.Revision, "local-admin", ct)));
        api.MapPut("/releases/{id:guid}", (Guid id, UpdateRelease request, ILudariumStore store, CancellationToken ct) =>
            store.UpdateReleaseAsync(id, request.Title, request.Platform, request.Region, request.Revision,
                request.ExpectedVersion, "local-admin", ct));
        api.MapDelete("/releases/{id:guid}", async (Guid id, long expectedVersion, ILudariumStore store, CancellationToken ct) =>
        {
            await store.DeleteReleaseAsync(id, expectedVersion, "local-admin", ct);
            return Results.NoContent();
        });
        api.MapGet("/findings", (ILudariumStore store, CancellationToken ct) => store.ListFindingsAsync(ct));
        api.MapGet("/catalog-sources", (ICatalogStore store, CancellationToken ct) => store.ListCatalogSourcesAsync(ct));
        api.MapPost("/catalog-sources/logiqx", async (string name, string version, HttpRequest request, ICatalogImporter importer, CancellationToken ct) =>
        {
            if (request.ContentLength is > 536_870_912) return Results.Problem("Catalog exceeds the 512 MiB import limit.", statusCode: 413);
            var source = await importer.ImportLogiqxAsync(name, version, request.Body, ct);
            return Results.Created($"/api/v1/catalog-sources/{source.Id}", source);
        });
        api.MapGet("/match-candidates", (ICatalogStore store, CancellationToken ct) => store.ListMatchCandidatesAsync(ct));
        api.MapPost("/snapshots", async (CreateSnapshot request, ILudariumStore store, CancellationToken ct) => Results.Created("/api/v1/snapshots", await store.CreateSnapshotAsync(request.Name, ct)));
        api.MapGet("/snapshots", (ILudariumStore store, CancellationToken ct) => store.ListSnapshotsAsync(ct));
        api.MapPost("/snapshots/compare", async (CompareSnapshots request, ILudariumStore store, ISnapshotComparer comparer, CancellationToken ct) =>
        {
            var before = await store.GetSnapshotAsync(request.BeforeId, ct); var after = await store.GetSnapshotAsync(request.AfterId, ct);
            return before is null || after is null ? Results.NotFound() : Results.Ok(comparer.Compare(before, after));
        });
        api.MapGet("/events", async (HttpContext context, ILudariumStore store, CancellationToken ct) =>
        {
            context.Response.Headers.ContentType = "text/event-stream";
            while (!ct.IsCancellationRequested)
            {
                var scans = await store.ListScansAsync(ct);
                await context.Response.WriteAsync($"event: progress\ndata: {JsonSerializer.Serialize(scans.Take(20))}\n\n", ct);
                await context.Response.Body.FlushAsync(ct); await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        });
        api.MapPost("/exports", async (ExportRequest request, IInventoryExportService service, CancellationToken ct) =>
            Results.Ok(await service.CreateAsync(request.Format, ct)));
        api.MapPost("/game-catalog/exports", async (ExportRequest request, IGameCatalogExportService service, CancellationToken ct) =>
            Results.Ok(await service.CreateAsync(request.Format, ct)));
        api.MapGet("/game-catalog/exports/{fileName}", async (string fileName, IGameCatalogExportService service, CancellationToken ct) =>
        {
            if (await service.OpenAsync(fileName, ct) is not { } export) return Results.NotFound();
            return Results.Stream(export.Content, export.ContentType, fileDownloadName: export.FileName,
                enableRangeProcessing: true, entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{export.Length:x}\""));
        });
        api.MapPost("/support-bundles", async (ISupportBundleService service, CancellationToken ct) => Results.Ok(await service.CreateAsync(ct)));
    }
}
