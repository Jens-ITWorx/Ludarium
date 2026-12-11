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

/// <summary>Artifacts, bundles, review items and groups, review operations and game deduplication.</summary>
internal static class ReviewEndpoints
{
    public static void MapReviewEndpoints(this RouteGroupBuilder api, WebApplication app)
    {
        api.MapGet("/artifacts", (string? q, int? page, int? pageSize, ILudariumStore store, CancellationToken ct) => store.SearchArtifactsAsync(q, page ?? 1, pageSize ?? 50, ct));
        api.MapGet("/artifacts/{id:guid}", async (Guid id, ILudariumStore store, CancellationToken ct) =>
            await store.GetArtifactDetailsAsync(id, ct) is { } details ? TypedResults.Ok(details) : Results.NotFound())
            .Produces<ArtifactDetails>().Produces(StatusCodes.Status404NotFound);
        api.MapGet("/artifacts/duplicates", (ILudariumStore store, CancellationToken ct) => store.GetDuplicatesAsync(ct));
        api.MapGet("/artifacts/{id:guid}/archive-members", (Guid id, ILudariumStore store, CancellationToken ct) => store.ListArchiveMembersAsync(id, ct));
        api.MapGet("/bundles", (ILudariumStore store, CancellationToken ct) => store.ListBundlesAsync(ct));
        api.MapGet("/review-items", (ReviewState? state, string? reason, int? page, int? pageSize, ILudariumStore store, CancellationToken ct) => store.SearchReviewsAsync(state, reason, page ?? 1, pageSize ?? 50, ct));
        api.MapGet("/review-groups", (ReviewState? state, ILudariumStore store, CancellationToken ct) => store.ListReviewGroupsAsync(state ?? ReviewState.Open, ct));
        api.MapGet("/review-group-items", (ReviewState? state, string? category, string? q, string? library,
            string? platform, Severity? severity, DateTimeOffset? since, ReviewGroupOrder? order,
            int? page, int? pageSize, ReviewGrouping? grouping, bool? includeDisabled, ILudariumStore store, CancellationToken ct) =>
            store.SearchReviewGroupsAsync(new ReviewGroupQuery
            {
                State = state ?? ReviewState.Open,
                Category = category,
                Search = q,
                Library = library,
                Platform = platform,
                Severity = severity,
                Since = since,
                Order = order ?? ReviewGroupOrder.Recommended,
                Grouping = grouping ?? ReviewGrouping.Title,
                IncludeDisabledLibraries = includeDisabled ?? false,
                Page = page ?? 1,
                PageSize = pageSize ?? 50
            }, ct));
        api.MapPost("/review-groups/resolve", async (ResolveReviewGroup request, ILudariumStore store, CancellationToken ct) =>
        {
            try { return Results.Ok(await store.ResolveReviewGroupAsync(request.Ids, request.ExpectedCount, request.Resolution, "local-admin", ct)); }
            catch (ConcurrencyException exception) { return ApiProblem.Conflict(exception.Message); }
        });
        api.MapPost("/review-groups/defer", async (ResolveReviewGroup request, ILudariumStore store, CancellationToken ct) =>
        {
            try { return Results.Ok(await store.DeferReviewGroupAsync(request.Ids, request.ExpectedCount, request.Resolution, "local-admin", ct)); }
            catch (ConcurrencyException exception) { return ApiProblem.Conflict(exception.Message); }
        });
        api.MapPost("/review-groups/reopen", async (ReopenReviewGroup request, ILudariumStore store, CancellationToken ct) =>
        {
            try { return Results.Ok(await store.ReopenReviewGroupAsync(request.Ids, request.ExpectedCount, request.SourceState, request.Resolution, "local-admin", ct)); }
            catch (ConcurrencyException exception) { return ApiProblem.Conflict(exception.Message); }
            catch (ArgumentException exception) { return ApiProblem.BadRequest(exception.Message); }
        });
        api.MapPost("/review-groups/apply", async (ApplyReviewGroupAction request, ILudariumStore store, CancellationToken ct) =>
        {
            try { return Results.Ok(await store.ApplyReviewGroupActionAsync(request.Ids, request.ExpectedCount, request.Action, request.Platform, request.PathPattern, "local-admin", ct, request.MediaType)); }
            catch (FolderExclusionConflictException exception) { return ApiProblem.Conflict(exception.Message, extensions: new Dictionary<string, object?> { ["preview"] = exception.Preview }); }
            catch (ConcurrencyException exception) { return ApiProblem.Conflict(exception.Message); }
            catch (ArgumentException exception) { return ApiProblem.BadRequest(exception.Message); }
        });
        api.MapPost("/review-groups/exclusion-preview", async (PreviewFolderExclusion request, ILudariumStore store, CancellationToken ct) =>
        {
            try { return Results.Ok(await store.PreviewFolderExclusionAsync(request.Ids, request.PathPattern, ct)); }
            catch (ConcurrencyException exception) { return ApiProblem.Conflict(exception.Message); }
            catch (ArgumentException exception) { return ApiProblem.BadRequest(exception.Message); }
        });
        api.MapPost("/review-groups/preview", async (PreviewReviewGroup request, ILudariumStore store, CancellationToken ct) =>
        {
            try { return Results.Ok(await store.PreviewReviewGroupAsync(request.Ids, ct)); }
            catch (ArgumentException exception) { return ApiProblem.BadRequest(exception.Message); }
        });
        api.MapGet("/games/duplicates", (IGameMergeStore merges, CancellationToken ct) => merges.ListDuplicateGamesAsync(ct));
        api.MapPost("/games/merge-preview", async (MergeGamesRequest request, IGameMergeStore merges, CancellationToken ct) =>
            Results.Ok(await merges.PreviewGameMergeAsync(request.SurvivorId, request.MergedIds, ct)));
        api.MapPost("/games/merge", async (MergeGamesRequest request, IGameMergeStore merges, GameArtworkStore artwork, CancellationToken ct) =>
        {
            try
            {
                var merge = await merges.MergeGamesAsync(request.SurvivorId, request.MergedIds, request.ExpectedVersions ?? new Dictionary<Guid, long>(), "local-admin", ct);
                foreach (var merged in merge.MergedIds) artwork.CopyAll(merged, merge.SurvivorId);
                return Results.Ok(merge);
            }
            catch (GameMergeUndoConflictException exception) { return ApiProblem.Conflict(exception.Message); }
        });
        api.MapGet("/games/merges", (int? limit, IGameMergeStore merges, CancellationToken ct) => merges.ListGameMergesAsync(limit ?? 20, ct));
        api.MapPost("/games/merges/{id:guid}/undo", async (Guid id, IGameMergeStore merges, CancellationToken ct) =>
        {
            try { await merges.UndoGameMergeAsync(id, "local-admin", ct); return Results.NoContent(); }
            catch (GameMergeUndoConflictException exception) { return ApiProblem.Conflict(exception.Message); }
        });
        api.MapPost("/games/dangling-links/cleanup", async (IGameMergeStore merges, CancellationToken ct) =>
            Results.Ok(new { removed = await merges.RemoveDanglingGameLinksAsync("local-admin", ct) }));
        api.MapGet("/review-operations", (int? limit, ILudariumStore store, CancellationToken ct) => store.ListReviewOperationsAsync(limit ?? 20, ct));
        api.MapPost("/review-operations/{id:guid}/undo", async (Guid id, ILudariumStore store, CancellationToken ct) => { await store.UndoReviewOperationAsync(id, "local-admin", ct); return Results.NoContent(); });
        api.MapPost("/review-items/{id:guid}/resolve", async (Guid id, ResolveReview request, ILudariumStore store, CancellationToken ct) =>
        {
            try { return Results.Ok(await store.ResolveReviewAsync(id, request.Resolution, "local-admin", ct)); }
            catch (ConcurrencyException exception) { return ApiProblem.Conflict(exception.Message); }
            catch (ArgumentException exception) { return ApiProblem.BadRequest(exception.Message); }
        });
        api.MapPost("/review-items/{id:guid}/defer", async (Guid id, ILudariumStore store, CancellationToken ct) =>
        {
            try { return Results.Ok(await store.SetReviewStateAsync(id, ReviewState.Deferred, "local-admin", ct)); }
            catch (ConcurrencyException exception) { return ApiProblem.Conflict(exception.Message); }
        });
        api.MapPost("/review-items/{id:guid}/reopen", async (Guid id, ILudariumStore store, CancellationToken ct) =>
        {
            try { return Results.Ok(await store.SetReviewStateAsync(id, ReviewState.Open, "local-admin", ct)); }
            catch (ConcurrencyException exception) { return ApiProblem.Conflict(exception.Message); }
        });
        api.MapPost("/resolutions/{id:guid}/undo", async (Guid id, ILudariumStore store, CancellationToken ct) => { await store.UndoResolutionAsync(id, "local-admin", ct); return Results.Ok(); });
    }
}
