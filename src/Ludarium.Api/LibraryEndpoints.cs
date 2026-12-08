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

/// <summary>Library roots and scans.</summary>
internal static class LibraryEndpoints
{
    public static void MapLibraryEndpoints(this RouteGroupBuilder api, WebApplication app)
    {
        api.MapGet("/libraries", (ILudariumStore store, CancellationToken ct) => store.ListLibrariesAsync(ct));
        api.MapGet("/libraries/health", (ILudariumStore store, CancellationToken ct) => store.ListLibraryHealthAsync(ct));
        api.MapPost("/libraries", async (CreateLibrary request, ILudariumStore store, IConfiguration configuration, CancellationToken ct) =>
        {
            if (LibraryRootPolicy.Refusal(request.Path, configuration[LibraryRootPolicy.EnvironmentVariable]) is { } refusal)
                return ApiProblem.BadRequest(refusal);
            var root = LibraryRoot.Create(request.Name, request.Path, request.Kind, request.Recursive, request.HashPolicy, request.InspectArchives, request.MaxConcurrency);
            await store.UpsertLibraryAsync(root, ct); return Results.Created($"/api/v1/libraries/{root.Id}", root);
        });
        api.MapGet("/libraries/{id:guid}", async (Guid id, ILudariumStore store, CancellationToken ct) =>
            await store.GetLibraryAsync(id, ct) is { } root ? Results.Ok(root) : Results.NotFound());
        api.MapPatch("/libraries/{id:guid}", async (Guid id, UpdateLibrary request, ILudariumStore store, CancellationToken ct) =>
        {
            var root = await store.GetLibraryAsync(id, ct); if (root is null) return Results.NotFound();
            if (root.Version != request.ExpectedVersion) return ApiProblem.Conflict("The library changed after it was loaded.");
            var updated = root with
            {
                Name = request.Name.Trim(),
                Enabled = request.Enabled,
                HashPolicy = request.HashPolicy,
                InspectArchives = request.InspectArchives,
                MaxConcurrency = Math.Clamp(request.MaxConcurrency, 1, 8),
                Version = root.Version + 1
            };
            await store.UpsertLibraryAsync(updated, ct); return Results.Ok(updated);
        });
        api.MapPost("/libraries/{id:guid}/verify", async (Guid id, ILudariumStore store, IReadOnlyLibraryFileSystem fs, CancellationToken ct) =>
        {
            var root = await store.GetLibraryAsync(id, ct); if (root is null) return Results.NotFound();
            var result = fs.Verify(root.Path); var updated = root with { IsAvailable = result.Available, IsReadOnly = result.IsReadOnly, HasEntries = result.HasEntries, LastVerifiedAt = DateTimeOffset.UtcNow, Version = root.Version + 1 };
            await store.UpsertLibraryAsync(updated, ct); return Results.Ok(new { library = updated, verification = result });
        });
        api.MapPost("/libraries/{id:guid}/scans", async (Guid id, StartScan request, HttpContext http, IScanCoordinator scans, CancellationToken ct) =>
        {
            if (!ScanRequests.TryParseMode(request.Mode, out var mode))
                return ApiProblem.BadRequest(ScanRequests.UnknownModeMessage);
            var scan = await scans.RequestAsync(id, mode, http.Request.Headers["Idempotency-Key"].FirstOrDefault(), ct);
            return Results.Accepted($"/api/v1/scans/{scan.Id}", scan);
        });
        api.MapGet("/scans", (ILudariumStore store, CancellationToken ct) => store.ListScansAsync(ct));
        api.MapGet("/scans/{id:guid}", async (Guid id, ILudariumStore store, CancellationToken ct) => await store.GetScanAsync(id, ct) is { } scan ? Results.Ok(scan) : Results.NotFound());
        api.MapPost("/scans/{id:guid}/cancel", (Guid id, ILudariumStore store, CancellationToken ct) => ScanControlEndpoint.ApplyAsync(store, id, ScanControl.Cancel, ct));
        api.MapPost("/scans/{id:guid}/pause", (Guid id, ILudariumStore store, CancellationToken ct) => ScanControlEndpoint.ApplyAsync(store, id, ScanControl.Pause, ct));
        api.MapPost("/scans/{id:guid}/resume", (Guid id, ILudariumStore store, CancellationToken ct) => ScanControlEndpoint.ApplyAsync(store, id, ScanControl.Resume, ct));
        api.MapPost("/scans/{id:guid}/retry", async (Guid id, ILudariumStore store, IScanCoordinator scans, CancellationToken ct) =>
        {
            var scan = await store.GetScanAsync(id, ct); if (scan is null) return Results.NotFound();
            if (scan.State is not (ScanState.Failed or ScanState.Cancelled)) return ApiProblem.Conflict("Only failed or cancelled scans can be retried.");
            var retry = await scans.RequestAsync(scan.LibraryId, scan.Mode, $"retry:{id:N}:{DateTimeOffset.UtcNow:O}", ct);
            return Results.Accepted($"/api/v1/scans/{retry.Id}", retry);
        });
    }
}
