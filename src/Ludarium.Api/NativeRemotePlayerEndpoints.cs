using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;
using Yarp.ReverseProxy.Forwarder;

namespace Ludarium.Api;

public sealed record NativeRemotePlayerAction(string? Action);
public sealed record NativeRemotePlayerConnection(bool Connected);

/// <summary>
/// Maps the identical route surface every native remote player exposes.
/// </summary>
/// <remarks>
/// Routes, cookies and status codes are derived from <see cref="NativeRemotePlayer"/>, so a new
/// player gets its capability, session, action, exit and proxy endpoints from its description alone.
/// Only <see cref="INativeLaunchResolver"/> is written per player.
/// </remarks>
public static class NativeRemotePlayerEndpoints
{
    private const int MaximumCapabilityBatch = 50;

    /// <summary>How many restore points a player offers. The vault keeps the full history.</summary>
    private const int MaximumRestorePoints = 10;

    public static void MapNativeRemotePlayers(this WebApplication app, RouteGroupBuilder api)
    {
        var runtimes = app.Services.GetRequiredService<NativeRemotePlayerRuntimes>();
        foreach (var runtime in runtimes.All)
        {
            MapCapabilities(api, runtime);
            MapSessions(app, api, runtime);
            MapSaveData(app, api, runtime);
            MapProxy(app, runtime);
        }
    }

    /// <summary>Source type recorded on every vault revision captured from a native sidecar.</summary>
    public const string SaveDataSourceType = "NativeRemotePlayerV1";

    /// <summary>
    /// Brings native remote players into the Game Data Vault.
    /// </summary>
    /// <remarks>
    /// Browser saves have always been versioned, SHA-256 evidenced revisions with a download history.
    /// Native players kept theirs inside the sidecar's own volume, where Ludarium could neither back
    /// them up nor restore them to a point. These two routes close that gap using the same vault.
    /// </remarks>
    private static void MapSaveData(WebApplication app, RouteGroupBuilder api, NativeRemotePlayerRuntime runtime)
    {
        var player = runtime.Player;
        var entryName = $"{player.Emulator} save data";

        api.MapGet($"/games/{{id:guid}}/{player.Key}-save-data", async (Guid id,
            IGameDataVaultStore store, CancellationToken ct) =>
        {
            var entryId = BrowserGameDataPolicy.StableEntryId(id, player.Key, GameDataKind.Save);
            var entry = await store.GetGameDataAsync(entryId, ct);
            if (entry is null || entry.Entry.GameId != id)
                return Results.Ok(new { entryId, revisionCount = 0, revisions = Array.Empty<object>() });
            var revisions = await store.ListGameDataRevisionsAsync(entryId, 1, MaximumRestorePoints, ct);
            return Results.Ok(new
            {
                entryId,
                entry.Entry.RevisionCount,
                revisions = revisions.Items.Select(revision => new
                {
                    revision.Id,
                    revision.Sequence,
                    revision.Length,
                    revision.Sha256,
                    revision.CreatedAt,
                    current = revision.Id == entry.Entry.CurrentRevisionId
                })
            });
        });

        api.MapPost($"/games/{{id:guid}}/{player.Key}-save-data", async (Guid id, ILudariumStore catalog,
            IGameDataVaultStore store, GameDataVaultFileStore files, CancellationToken ct) =>
        {
            if (await catalog.GetGameAsync(id, ct) is null) return Results.NotFound();
            if (!runtime.Configured)
                return Results.Problem(title: $"Embedded {player.Emulator} player unavailable",
                    detail: $"Enable the optional isolated {player.Emulator} deployment profile.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            // A capture taken while a title runs sees whatever the emulator has flushed. That is
            // usually the last in-game save, but it can be a partial write, so the revision says so
            // rather than presenting every capture as equally trustworthy.
            var running = (await runtime.Control.GetStatusAsync(ct)).Running;

            await using var archive = await runtime.Control.DownloadSaveDataAsync(ct);
            if (archive is null)
                return Results.Problem(title: $"{player.Emulator} save data is unavailable",
                    detail: $"The isolated {player.Emulator} runtime did not return its save directory, or its configured save directories are still empty.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            var entryId = BrowserGameDataPolicy.StableEntryId(id, player.Key, GameDataKind.Save);
            var existing = await store.GetGameDataAsync(entryId, ct);
            if (existing is not null && existing.Entry.GameId != id) return Results.Conflict();
            var uploaded = await files.SaveAsync(id, entryId, Guid.NewGuid(),
                $"{player.Key}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.tar.gz", archive, null,
                $"{player.Key}-player", ct, SaveDataSourceType, player.Key);
            try
            {
                var saved = await store.SaveGameDataRevisionAsync(id, entryId,
                    new(GameDataKind.Save, entryName, player.Emulator, "remote-player",
                        running
                            ? $"Captured from the isolated {player.Emulator} runtime while a title was running."
                            : $"Captured from the isolated {player.Emulator} runtime."),
                    existing?.Entry.Version ?? 0, uploaded, $"{player.Key}-player", ct);
                if (saved.CurrentRevision.Id != uploaded.Id) files.Delete(uploaded);
                if (app.Logger.IsEnabled(LogLevel.Information))
                    app.Logger.LogInformation("Captured {Emulator} save data revision {Sequence} for game {GameId}",
                        player.Emulator, saved.CurrentRevision.Sequence, id);
                return Results.Ok(new
                {
                    saved.Entry.Id,
                    saved.Entry.Version,
                    saved.Entry.RevisionCount,
                    saved.CurrentRevision.Sequence,
                    saved.CurrentRevision.Length,
                    saved.CurrentRevision.Sha256,
                    capturedWhileRunning = running
                });
            }
            catch
            {
                files.Delete(uploaded);
                throw;
            }
        });

        api.MapPost($"/games/{{id:guid}}/{player.Key}-save-data/restore", async (Guid id, Guid? revisionId,
            IGameDataVaultStore store, GameDataVaultFileStore files, CancellationToken ct) =>
        {
            if (!runtime.Configured)
                return Results.Problem(title: $"Embedded {player.Emulator} player unavailable",
                    detail: $"Enable the optional isolated {player.Emulator} deployment profile.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            var entryId = BrowserGameDataPolicy.StableEntryId(id, player.Key, GameDataKind.Save);
            var entry = await store.GetGameDataAsync(entryId, ct);
            if (entry is null || entry.Entry.GameId != id) return Results.NotFound();

            var revision = revisionId is null ? entry.CurrentRevision
                : await store.GetGameDataRevisionAsync(revisionId.Value, ct);
            // A revision from another entry must never be pushed into this player's save directory.
            if (revision is null || revision.EntryId != entryId) return Results.NotFound();

            var stored = await files.OpenAsync(revision, ct);
            if (stored is null)
                return Results.Problem(title: "Stored save data is missing",
                    detail: "The vault no longer holds the payload for this revision.",
                    statusCode: StatusCodes.Status410Gone);

            await using var content = stored.Content;
            if (!await runtime.Control.UploadSaveDataAsync(content, stored.Length, ct))
                return Results.Problem(title: $"{player.Emulator} save data could not be restored",
                    detail: $"The isolated {player.Emulator} runtime rejected the stored revision.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            if (app.Logger.IsEnabled(LogLevel.Information))
                app.Logger.LogInformation("Restored {Emulator} save data revision {Sequence} for game {GameId}",
                    player.Emulator, revision.Sequence, id);
            return Results.Ok(new { revision.Id, revision.Sequence, revision.Sha256, revision.Length });
        });
    }

    /// <summary>
    /// A player is only usable when it is configured <em>and</em> its sidecar answers a live probe.
    /// Configuration alone proves intent, not that the container is up.
    /// </summary>
    private static async Task<(bool Ready, bool AutomaticRestore)> ProbeAsync(
        NativeRemotePlayerRuntime runtime, CancellationToken ct)
    {
        if (!runtime.Configured) return (false, false);
        var status = await runtime.Control.GetStatusAsync(ct);
        return (status.Reachable, status.Reachable && status.SaveDataSupported);
    }

    private static void MapCapabilities(RouteGroupBuilder api, NativeRemotePlayerRuntime runtime)
    {
        var player = runtime.Player;

        api.MapGet($"/games/{{id:guid}}/{player.Key}-play-capability",
            async (Guid id, NativeLaunchResolvers resolvers, CancellationToken ct) =>
            {
                var (ready, automaticRestore) = await ProbeAsync(runtime, ct);
                return Results.Ok(await resolvers[player.Key]
                    .EvaluateAsync(id, ready, automaticRestore, DateTimeOffset.UtcNow, ct));
            });

        api.MapGet($"/games/{player.Key}-play-capabilities",
            async (string? ids, NativeLaunchResolvers resolvers, CancellationToken ct) =>
            {
                if (!TryParseBatch(ids, out var gameIds))
                    return ApiProblem.BadRequest($"Supply between 1 and {MaximumCapabilityBatch} valid game ids.");
                var (ready, automaticRestore) = await ProbeAsync(runtime, ct);
                var checkedAt = DateTimeOffset.UtcNow;
                var resolver = resolvers[player.Key];
                var capabilities = await Task.WhenAll(gameIds.Select(gameId =>
                    resolver.EvaluateAsync(gameId, ready, automaticRestore, checkedAt, ct)));
                return Results.Ok(capabilities);
            });
    }

    private static void MapSessions(WebApplication app, RouteGroupBuilder api, NativeRemotePlayerRuntime runtime)
    {
        var player = runtime.Player;

        api.MapPost($"/games/{{id:guid}}/{player.SessionRoute}", async (Guid id, HttpContext context,
            ILibraryExperienceStore experience, NativeLaunchResolvers resolvers, CancellationToken ct) =>
        {
            if (!runtime.Configured)
                return Results.Problem(title: $"Embedded {player.Emulator} player unavailable",
                    detail: $"Enable the optional isolated {player.Emulator} deployment profile and complete its runtime gate.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            var resolution = await resolvers[player.Key].ResolveAsync(id, runtime.Control, ct);
            if (resolution.Rejected)
                return resolution.RejectStatus == StatusCodes.Status400BadRequest
                    ? ApiProblem.BadRequest(resolution.RejectDetail ?? "The launch request was not accepted.")
                    : Results.Problem(title: resolution.RejectTitle, detail: resolution.RejectDetail,
                        statusCode: resolution.RejectStatus);

            await runtime.SessionOperations.WaitAsync(ct);
            try
            {
                var ticket = runtime.Sessions.Create(id, runtime.Proxy.BuildLaunchUrl(context.Request),
                    runtime.Proxy.BuildExternalUrl(context.Request), resolution.Platform,
                    reclaimDisconnected: runtime.CanReclaimDisconnectedSessions);
                try
                {
                    await runtime.Control.LaunchAsync(resolution.RuntimePath!, ct);
                }
                catch
                {
                    runtime.Sessions.End(ticket.Session.Id);
                    throw;
                }
                context.Response.Cookies.Append(player.CookieName, ticket.Token,
                    runtime.Sessions.Cookie(ticket.Session.ExpiresAt,
                        runtime.Proxy.SecureCookies(context.Request),
                        runtime.Proxy.CookieDomain(context.Request)));
                if (app.Logger.IsEnabled(LogLevel.Information))
                    app.Logger.LogInformation("Embedded {Emulator} player session {SessionId} started for game {GameId}",
                        player.Emulator, ticket.Session.Id, id);
                try { await experience.RecordGamePlayedAsync(id, "local-admin", ct); }
                catch (Exception exception)
                {
                    app.Logger.LogWarning(exception, "Could not record {Emulator} play history for game {GameId}",
                        player.Emulator, id);
                }
                return Results.Created($"/api/v1/{player.SessionRoute}/{ticket.Session.Id}", ticket.Session);
            }
            catch (NativeRemotePlayerCapacityException exception)
            {
                return Results.Problem(title: $"{player.Emulator} player capacity reached",
                    detail: exception.Message, statusCode: StatusCodes.Status429TooManyRequests);
            }
            catch (NativeRemotePlayerControlException exception)
            {
                return Results.Problem(title: $"{player.Emulator} title could not start",
                    detail: exception.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            finally { runtime.SessionOperations.Release(); }
        });

        if (player == NativeRemotePlayerRegistry.Switch2)
        {
            api.MapGet($"/{player.SessionRoute}/{{id:guid}}/connection", (Guid id, HttpContext context) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                if (!runtime.CanReclaimDisconnectedSessions) return Results.NoContent();
                return runtime.Sessions.IsConnected(id) is { } connected
                    ? Results.Ok(new NativeRemotePlayerConnection(connected))
                    : Results.NotFound();
            }).Produces<NativeRemotePlayerConnection>()
              .Produces(StatusCodes.Status204NoContent)
              .Produces(StatusCodes.Status404NotFound);
        }

        api.MapPost($"/{player.SessionRoute}/{{id:guid}}/actions",
            async (Guid id, NativeRemotePlayerAction input, CancellationToken ct) =>
            {
                if (runtime.Sessions.Get(id) is null) return Results.NotFound();
                var action = input.Action?.Trim().ToLowerInvariant();
                if (action is null || !player.Actions.Contains(action))
                    return ApiProblem.BadRequest($"Unsupported {player.Emulator} player action.");
                try
                {
                    await runtime.Control.ActionAsync(action, ct);
                    return Results.Accepted();
                }
                catch (NativeRemotePlayerControlException exception)
                {
                    return Results.Problem(title: $"{player.Emulator} player control failed",
                        detail: exception.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            });

        // This route is protected by the administrator bearer token. The player capability cookie is
        // intentionally scoped to the proxy path and therefore cannot authorize an API request.
        api.MapDelete($"/{player.SessionRoute}/{{id:guid}}", async (Guid id, HttpContext context,
            CancellationToken ct) =>
        {
            await runtime.SessionOperations.WaitAsync(ct);
            try
            {
                if (!runtime.Sessions.End(id)) return Results.NotFound();
                context.Response.Cookies.Delete(player.CookieName,
                    runtime.Sessions.ExpiredCookie(runtime.Proxy.SecureCookies(context.Request),
                        runtime.Proxy.CookieDomain(context.Request)));
                if (!runtime.Sessions.HasActiveSession)
                {
                    var stopped = await runtime.Control.TryStopAsync(ct);
                    if (!stopped && app.Logger.IsEnabled(LogLevel.Warning))
                        app.Logger.LogWarning("Could not stop the {Emulator} title after session {SessionId} ended",
                            player.Emulator, id);
                }
                if (app.Logger.IsEnabled(LogLevel.Information))
                    app.Logger.LogInformation("Embedded {Emulator} player session {SessionId} ended",
                        player.Emulator, id);
                return Results.NoContent();
            }
            finally { runtime.SessionOperations.Release(); }
        });
    }

    private static void MapProxy(WebApplication app, NativeRemotePlayerRuntime runtime)
    {
        var player = runtime.Player;
        app.Map($"{player.ProxyPath}/{{**catchAll}}", async (HttpContext context) =>
        {
            if (!runtime.Proxy.Configured)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await context.Response.WriteAsync($"The embedded {player.Emulator} player is not configured.",
                    context.RequestAborted);
                return;
            }
            if (!runtime.Proxy.AcceptsProxyRequest(context.Request))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var token = context.Request.Cookies[player.CookieName];
            var trackConnection = runtime.CanReclaimDisconnectedSessions && context.WebSockets.IsWebSocketRequest;
            var connection = trackConnection ? runtime.Sessions.OpenConnection(token) : null;
            if (trackConnection ? connection is null : !runtime.Sessions.Authorizes(token))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync(
                    $"This {player.Emulator} player session is missing, expired or closed.", context.RequestAborted);
                return;
            }
            ForwarderError error;
            try { error = await runtime.Forwarder.SendAsync(context, runtime.Proxy); }
            finally
            {
                if (connection is { } id) runtime.Sessions.CloseConnection(id);
            }
            if (error != ForwarderError.None && !context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                await context.Response.WriteAsync($"The isolated {player.Emulator} runtime could not be reached.",
                    context.RequestAborted);
            }
        });
    }

    private static bool TryParseBatch(string? ids, out Guid[] gameIds)
    {
        var requested = (ids ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (requested.Length is 0 or > MaximumCapabilityBatch || requested.Any(value => !Guid.TryParse(value, out _)))
        {
            gameIds = [];
            return false;
        }
        gameIds = requested.Select(Guid.Parse).Distinct().ToArray();
        return true;
    }
}
