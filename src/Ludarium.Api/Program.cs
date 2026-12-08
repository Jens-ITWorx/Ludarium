using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;
using Ludarium.Api;
using Yarp.ReverseProxy.Forwarder;

var validateConfigurationOnly = StartupConfiguration.IsValidationRequest(args);
var builder = WebApplication.CreateBuilder(StartupConfiguration.HostArguments(args));
var configurationErrors = StartupConfiguration.Validate(builder.Configuration, builder.Environment.IsDevelopment());
if (validateConfigurationOnly)
{
    // Runs before PostgreSQL starts in the container: report and exit without building the host.
    foreach (var error in configurationErrors)
        Console.Error.WriteLine($"Ludarium configuration error: {error}");
    if (configurationErrors.Count == 0)
        Console.WriteLine("Ludarium configuration is valid.");
    Environment.ExitCode = configurationErrors.Count == 0 ? 0 : StartupConfiguration.ConfigurationErrorExitCode;
    return;
}
if (configurationErrors.Count > 0)
    throw new InvalidOperationException(string.Join(" ", configurationErrors));
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(options =>
{
    options.IncludeScopes = true;
    options.UseUtcTimestamp = true;
    options.TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
});
// The container supervisor gives the API 25 seconds after SIGTERM before it stops PostgreSQL, so
// hosted services must finish within that window.
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(20));
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "60";
        await ApiProblem.WriteAsync(context.HttpContext, StatusCodes.Status429TooManyRequests, "Request rate limit reached",
            "Too many requests from this client; retry after the Retry-After interval.", cancellationToken);
    };
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        var address = context.Connection.RemoteIpAddress?.ToString() ?? "local";
        var profile = ApiRateLimits.For(context.Request.Method, context.Request.Path);
        return RateLimitPartition.GetFixedWindowLimiter($"{address}:{profile.Partition}", _ => new FixedWindowRateLimiterOptions
        { PermitLimit = profile.PermitLimit, Window = profile.Window, QueueLimit = 0 });
    });
});
var connection = StartupConfiguration.ResolveConnectionString(builder.Configuration, builder.Environment.IsDevelopment())!;
builder.Services.AddLudariumInfrastructure(connection, builder.Configuration["LUDARIUM_EXPORTS"]);
builder.Services.AddSingleton(new AppDataWriteProbe(Path.Combine(AppContext.BaseDirectory, "data")));
builder.Services.AddSingleton<WorkerHeartbeat>();
builder.Services.AddSingleton<DiskSpaceMonitor>();
builder.Services.AddHostedService<ScanWorker>();
builder.Services.AddSingleton(new DatabaseBackupService(connection, builder.Configuration["LUDARIUM_BACKUP_PATH"]));
// The folder shared with the emulator updater sidecar (ADR 0098); unset means the feature is off.
builder.Services.AddSingleton(new EmulatorUpdateStore(builder.Configuration["LUDARIUM_EMULATOR_UPDATES_ROOT"]));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHostedService<MaintenanceScheduler>();
builder.Services.AddSingleton(_ => new SystemSummaryCache(TimeProvider.System));
// Compression is wired only for the hashed /assets bundle (see the static file block below). Those
// files are public and carry no secret, so BREACH-style attacks have nothing to recover; API responses,
// which can echo operator input next to secrets, are never compressed.
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
    options.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
    options.MimeTypes = ["text/javascript", "application/javascript", "text/css", "application/json", "image/svg+xml"];
});
builder.Services.AddHttpForwarder();
// Every isolated native player is built from its registry description, so adding one is a
// registry entry plus a launch resolver rather than another copy of this whole vertical slice.
builder.Services.AddSingleton(provider => new NativeRemotePlayerRuntimes(
    NativeRemotePlayerRegistry.All.Select(player => new NativeRemotePlayerRuntime(
        player,
        NativeRemotePlayerProxyOptions.FromEnvironment(player),
        new NativeRemotePlayerSessionStore(player, TimeProvider.System),
        NativeRemotePlayerControlClient.FromEnvironment(player),
        options => new NativeRemotePlayerForwarder(provider.GetRequiredService<IHttpForwarder>(), options)))
        .ToArray()));
builder.Services.AddSingleton<INativeLaunchResolver, SwitchLaunchResolver>();
builder.Services.AddSingleton<INativeLaunchResolver, Switch2LaunchResolver>();
builder.Services.AddSingleton<INativeLaunchResolver, DolphinLaunchResolver>();
builder.Services.AddSingleton<NativeLaunchResolvers>();

var configuredAdminToken = builder.Configuration["LUDARIUM_ADMIN_TOKEN"];
var app = builder.Build();
var adminAuth = app.Services.GetRequiredService<AdminAuthService>();
app.UseExceptionHandler();
app.UseWebSockets();
app.UseRateLimiter();
app.Use(async (context, next) =>
{
    if (context.Request.Path.Equals("/player.html") ||
        context.Request.Path.Equals("/ps2-player.html") ||
        context.Request.Path.Equals("/n64-player.html") ||
        context.Request.Path.StartsWithSegments("/playjs"))
    {
        context.Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
        context.Response.Headers["Cross-Origin-Embedder-Policy"] = "require-corp";
        context.Response.Headers["Origin-Agent-Cluster"] = "?1";
    }
    if (context.Request.Path.StartsWithSegments("/emulatorjs") ||
        context.Request.Path.StartsWithSegments("/playjs") ||
        context.Request.Path.StartsWithSegments("/n64wasm") ||
        context.Request.Path.Equals("/player.js") ||
        context.Request.Path.Equals("/stored-archive.js") ||
        context.Request.Path.Equals("/ps2-player.js") ||
        context.Request.Path.Equals("/n64-player.js") ||
        context.Request.Path.StartsWithSegments("/api/v1/play-sessions"))
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
    if (NativeRemotePlayerRegistry.All.Any(player => context.Request.Path.StartsWithSegments(player.ProxyPath)))
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-site";
    var correlation = context.Request.Headers["X-Correlation-ID"].FirstOrDefault() ?? Guid.NewGuid().ToString("N");
    context.Response.Headers["X-Correlation-ID"] = correlation;
    using var scope = app.Logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlation });
    var started = System.Diagnostics.Stopwatch.GetTimestamp();
    var scopedPlayerRead = AdminTokenPolicy.IsScopedPlayerRead(context.Request.Path.Value);
    var authorization = context.Request.Headers.Authorization.ToString();
    var needsCredential = !string.IsNullOrEmpty(configuredAdminToken) && context.Request.Path.StartsWithSegments("/api") &&
        !scopedPlayerRead && !AdminAuthRoutes.IsPublic(context.Request.Method, context.Request.Path.Value);
    var authorized = !needsCredential || AdminTokenPolicy.Authorizes(authorization, configuredAdminToken!);
    // A password sign-in answers with a session key that is sent exactly like the token (ADR 0093).
    if (!authorized && AdminTokenPolicy.BearerValue(authorization) is { } sessionKey &&
        await adminAuth.AuthorizeSessionAsync(sessionKey, context.RequestAborted) is not null)
    {
        context.Items[AdminAuthEndpoints.SessionKeyItem] = sessionKey;
        authorized = true;
    }
    if (!authorized)
    {
        await ApiProblem.WriteAsync(context, StatusCodes.Status401Unauthorized, "Authentication required",
            "Sign in with the administrator password, or send the administrator token as a Bearer authorization header.");
    }
    else await next();
    // A body the framework could not bind is answered with 400 and nothing else: no field name, no
    // hint at what was expected, while every refusal Ludarium writes itself carries a message. Only
    // an answer that wrote nothing at all is filled in here.
    if (context.Response is { StatusCode: StatusCodes.Status400BadRequest, HasStarted: false } &&
        context.Request.Path.StartsWithSegments("/api"))
        await ApiProblem.WriteAsync(context, StatusCodes.Status400BadRequest, "The request could not be read",
            "A field is missing, has the wrong type, or names a value this API does not define. "
                + "Compare the request with the contract at /api/v1/openapi/v1.json.");
    var routineArtworkRead = HttpMethods.IsGet(context.Request.Method) && context.Request.Path.Value?.Contains("/artwork", StringComparison.OrdinalIgnoreCase) == true && context.Response.StatusCode < 400;
    var routineNativePlayerRead = context.Response.StatusCode < 400 &&
        NativeRemotePlayerRegistry.All.Any(player => context.Request.Path.StartsWithSegments(player.ProxyPath));
    var requestLogLevel = RequestLogPolicy.IsRoutinePoll(context.Request.Method, context.Request.Path, context.Response.StatusCode)
        ? LogLevel.Debug
        : LogLevel.Information;
    if (!routineArtworkRead && !routineNativePlayerRead && app.Logger.IsEnabled(requestLogLevel))
        app.Logger.Log(requestLogLevel, "HTTP {Method} {Path} completed {StatusCode} in {ElapsedMilliseconds} ms",
            context.Request.Method, context.Request.Path.Value, context.Response.StatusCode,
            System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
});
app.MapOpenApi("/api/v1/openapi/{documentName}.json");
app.MapHealthChecks("/health/live");
app.MapGet("/health/ready", async (PostgresStore store, AppDataWriteProbe appData, CancellationToken ct) =>
{
    SchemaCompatibilityState schema;
    try { schema = await store.GetSchemaCompatibilityAsync(ct); }
    catch (Exception) { return Results.Problem(title: "Database is not ready", detail: "The database connection is unavailable.", statusCode: 503); }
    // A rollback onto a database migrated by a newer release stays ready when that release declared
    // this schema compatible; anything else is refused rather than served against an unknown shape.
    if (!schema.IsReady)
        return Results.Problem(title: "Database is not ready", detail: "The database schema is not compatible with this release.", statusCode: 503);
    if (!appData.IsWritable())
        return Results.Problem(title: "Storage is not ready", detail: "The app data directory is not writable.", statusCode: 503);
    return Results.Ok(new { status = "ready" });
});

var api = app.MapGroup("/api/v1");
api.MapAdminAuthEndpoints();
api.MapSystemCapabilityEndpoints(app);
app.MapNativeRemotePlayers(api);
api.MapSystemOperationEndpoints(app);
api.MapLibraryEndpoints(app);
api.MapReviewEndpoints(app);
api.MapGameEndpoints(app);
api.MapPlayEndpoints(app);
api.MapOperationsEndpoints(app);

var webRoot = Path.Combine(app.Environment.ContentRootPath, "wwwroot");
app.MapGet("/favicon.ico", () => Results.Redirect("/favicon.svg", permanent: true));
if (Directory.Exists(webRoot))
{
    app.UseWhen(context => StaticAssetCaching.IsHashedBuildAsset(context.Request.Path),
        assets => assets.UseResponseCompression());
    app.UseDefaultFiles();
    app.UseStaticFiles(StaticAssetCaching.Options());
    app.MapFallbackToFile("index.html", StaticAssetCaching.Options());
}

await app.Services.GetRequiredService<ILudariumStore>().InitializeAsync(CancellationToken.None);
try
{
    var vaultStore = app.Services.GetRequiredService<IGameDataVaultStore>();
    var vaultFiles = app.Services.GetRequiredService<GameDataVaultFileStore>();
    var knownLocations = await vaultStore.ListGameDataRevisionLocationsAsync(CancellationToken.None);
    var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    var reconciliation = vaultFiles.Reconcile(new HashSet<string>(knownLocations, comparer));
    if (app.Logger.IsEnabled(LogLevel.Information))
        app.Logger.LogInformation(
            "Game Data Vault reconciliation removed {UploadCount} incomplete uploads and {OrphanCount} orphan revisions, reclaiming {ReclaimedBytes} bytes",
            reconciliation.RemovedUploads, reconciliation.RemovedOrphans, reconciliation.ReclaimedBytes);
}
catch (Exception exception)
{
    app.Logger.LogWarning(exception, "Game Data Vault reconciliation could not complete; no source-library content was affected");
}
try
{
    var firmwareStore = app.Services.GetRequiredService<IFirmwareStore>();
    var firmwareFiles = app.Services.GetRequiredService<FirmwareVaultFileStore>();
    var known = (await firmwareStore.ListFirmwareAssetsAsync(CancellationToken.None))
        .Select(asset => asset.Location).ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    var reconciliation = firmwareFiles.Reconcile(known);
    if (app.Logger.IsEnabled(LogLevel.Information))
        app.Logger.LogInformation("Firmware vault reconciliation removed {UploadCount} incomplete uploads and {OrphanCount} orphan files, reclaiming {ReclaimedBytes} bytes",
            reconciliation.RemovedUploads, reconciliation.RemovedOrphans, reconciliation.ReclaimedBytes);
}
catch (Exception exception)
{
    app.Logger.LogWarning(exception, "Firmware vault reconciliation could not complete; no source-library content was affected");
}
app.Run();

public sealed record CreateLibrary(string Name, string Path, LibraryKind Kind, bool Recursive = true, HashPolicy HashPolicy = HashPolicy.Sha256, bool InspectArchives = true, int MaxConcurrency = 1);
public sealed record UpdateLibrary(string Name, bool Enabled, HashPolicy HashPolicy, bool InspectArchives, int MaxConcurrency, long ExpectedVersion);
public sealed record StartScan(string? Mode);

/// <summary>
/// Reads the scan mode a client asked for.
/// </summary>
/// <remarks>
/// Binding it as an enum answered an unrecognised mode with an empty 400: no message, no hint at
/// what was expected. Reading the name here lets the answer name the modes that exist.
/// </remarks>
public static class ScanRequests
{
    public static string UnknownModeMessage { get; } =
        $"Unknown scan mode. Use one of: {string.Join(", ", Enum.GetNames<ScanMode>())}.";

    public static bool TryParseMode(string? value, out ScanMode mode) =>
        Enum.TryParse(value, ignoreCase: true, out mode) && Enum.IsDefined(mode);
}
public sealed record ResolveReview(string Resolution);
public sealed record ResolveReviewGroup(IReadOnlyList<Guid> Ids, int ExpectedCount, string Resolution);
public sealed record ReopenReviewGroup(IReadOnlyList<Guid> Ids, int ExpectedCount, ReviewState SourceState, string Resolution);
public sealed record ApplyReviewGroupAction(IReadOnlyList<Guid> Ids, int ExpectedCount, ReviewBulkAction Action, string? Platform, string? PathPattern,
    MediaType? MediaType = null);
public sealed record PreviewFolderExclusion(IReadOnlyList<Guid> Ids, string PathPattern);
public sealed record PreviewReviewGroup(IReadOnlyList<Guid> Ids);
public sealed record MergeGamesRequest(Guid SurvivorId, IReadOnlyList<Guid> MergedIds, IReadOnlyDictionary<Guid, long>? ExpectedVersions = null);
public sealed record ExportRequest(string Format);
public sealed record CreateSnapshot(string Name);
public sealed record CompareSnapshots(Guid BeforeId, Guid AfterId);
public sealed record CreateGame(string Title);
public sealed record UpdateWishlistItem(WishlistInput Item, long ExpectedVersion);
public sealed record UpdateGame(string Title, long ExpectedVersion);
public sealed record UpdateGameMetadata(string Value);
public sealed record UpdateGameGroup(GameCollectionInput Collection, long ExpectedVersion);
public sealed record CollectionGame(Guid GameId);
public sealed record TagInput(string Name);
public sealed record UpdateGameUserState(GameUserStateInput State, long ExpectedVersion);
public sealed record UpdatePlatformDefinition(PlatformDefinitionInput Platform, long ExpectedVersion);
public sealed record CreateRelease(Guid GameId, string Title, string? Platform, string? Region, string? Revision);
public sealed record UpdateRelease(string Title, string? Platform, string? Region, string? Revision, long ExpectedVersion);
public sealed record UpdateOperationalSettings(int ReviewRetentionDays, int AuditRetentionDays, int ExportRetentionDays,
    int DefaultPageSize, ScanMode DefaultScanMode, long ExpectedVersion,
    int? BackupIntervalHours = null, int? BackupRetentionCount = null, bool? HashBacklogEnabled = null,
    int? HashRateMegabytesPerSecond = null, int? MaintenanceWindowStartHour = null, int? MaintenanceWindowEndHour = null,
    bool? NightlyScanEnabled = null);

public sealed class ScanWorker(IServiceProvider services, WorkerHeartbeat heartbeat, ILogger<ScanWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var idle = new IdleBackoff();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = services.CreateScope(); var store = scope.ServiceProvider.GetRequiredService<ILudariumStore>();
                var coordinator = scope.ServiceProvider.GetRequiredService<IScanCoordinator>();
                // Oldest runnable scan first; a restart resumes interrupted scans in the order they were queued.
                var next = await store.GetNextRunnableScanAsync(stoppingToken);
                if (next is not null)
                {
                    idle.Reset();
                    heartbeat.Working($"scan {next.Id}");
                    using var watch = WatchProgress(async ct => await store.GetScanAsync(next.Id, ct) is { } scan
                        ? $"{scan.State}|{scan.Stage}|{scan.ItemsCompleted}|{scan.Checkpoint}" : null, $"scan {next.Id}", stoppingToken);
                    await coordinator.ExecuteAsync(next.Id, stoppingToken);
                    continue;
                }
                var job = await store.LeaseJobAsync(Environment.MachineName, TimeSpan.FromMinutes(2), stoppingToken);
                if (job is null) { heartbeat.Idle(); await Task.Delay(idle.NextIdleDelay(), stoppingToken); continue; }
                idle.Reset();
                heartbeat.Working($"{job.Kind} job {job.Id}");
                var jobId = job.Id;
                using var jobWatch = WatchProgress(async ct => (await store.GetJobAsync(jobId, ct))?.UpdatedAt.ToString("O"), $"{job.Kind} job {job.Id}", stoppingToken);
                if (job.Kind is not ("ArtworkEnrichment" or "MetadataEnrichment" or MaintenanceJobs.DatabaseBackup or MaintenanceJobs.HashBacklog or MaintenanceJobs.Retention))
                {
                    await store.UpdateJobAsync(job with { State = JobState.DeadLetter, Error = "No handler is registered for this job kind.", LeaseOwner = null, LeaseUntil = null, UpdatedAt = DateTimeOffset.UtcNow }, stoppingToken);
                    continue;
                }
                try
                {
                    if (job.Kind == MaintenanceJobs.Retention)
                    {
                        var removed = await MaintenanceJobs.RunRetentionAsync(store, scope.ServiceProvider.GetRequiredService<IConfiguration>()["LUDARIUM_EXPORTS"],
                            TimeProvider.System, stoppingToken);
                        if (logger.IsEnabled(LogLevel.Information))
                            logger.LogInformation("Retention removed {Reviews} reviews, {Operations} undo records, {Audit} audit events and {Exports} exports",
                                removed.Reviews, removed.Operations + removed.Resolutions, removed.AuditEvents, removed.Exports);
                        await store.UpdateJobAsync(job with { State = JobState.Completed, ItemsCompleted = 1, ItemsTotal = 1, LeaseOwner = null, LeaseUntil = null, UpdatedAt = DateTimeOffset.UtcNow }, stoppingToken);
                        continue;
                    }
                    if (job.Kind == MaintenanceJobs.HashBacklog)
                    {
                        await MaintenanceJobs.RunHashBacklogAsync(scope.ServiceProvider, store, job, TimeProvider.System, stoppingToken);
                        continue;
                    }
                    if (job.Kind == MaintenanceJobs.DatabaseBackup)
                    {
                        var settings = await store.GetOperationalSettingsAsync(stoppingToken);
                        var backup = await scope.ServiceProvider.GetRequiredService<DatabaseBackupService>()
                            .CreateAsync(settings.BackupRetentionCount, DateTimeOffset.UtcNow, stoppingToken);
                        if (logger.IsEnabled(LogLevel.Information))
                            logger.LogInformation("Catalog backup {Name} written ({Size} bytes)", backup.Name, backup.Size);
                        await store.UpdateJobAsync(job with { State = JobState.Completed, ItemsCompleted = 1, ItemsTotal = 1, LeaseOwner = null, LeaseUntil = null, UpdatedAt = DateTimeOffset.UtcNow }, stoppingToken);
                        continue;
                    }
                    var games = await store.ListGamesAsync(stoppingToken);
                    var releases = await store.ListReleasesAsync(null, stoppingToken);
                    Func<int, int, Task> progress = async (completed, total) =>
                    {
                        if ((await store.GetJobAsync(job.Id, stoppingToken))?.CancellationRequested == true)
                            throw new OperationCanceledException("Enrichment was cancelled by the operator.");
                        job = job with { ItemsCompleted = completed, ItemsTotal = total, LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(2), UpdatedAt = DateTimeOffset.UtcNow };
                        await store.UpdateJobAsync(job, stoppingToken);
                    };
                    if (job.Kind == "ArtworkEnrichment")
                    {
                        await scope.ServiceProvider.GetRequiredService<GameArtworkEnricher>().EnrichAsync(games, releases, stoppingToken, progress);
                        // Platform covers exist now; game-wide leftovers they replace are retired.
                        var retired = await store.RetireLegacyArtworkSelectionsAsync(stoppingToken);
                        if (retired > 0 && logger.IsEnabled(LogLevel.Information))
                            logger.LogInformation("Retired {Count} legacy game-wide cover selections", retired);
                    }
                    else
                        await scope.ServiceProvider.GetRequiredService<GameMetadataEnricher>().EnrichAsync(games, releases, stoppingToken, progress);
                    await store.UpdateJobAsync(job with { State = JobState.Completed, ItemsCompleted = games.Count, ItemsTotal = games.Count, LeaseOwner = null, LeaseUntil = null, UpdatedAt = DateTimeOffset.UtcNow }, stoppingToken);
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    await store.UpdateJobAsync(job with { State = JobState.Cancelled, CancellationRequested = true, LeaseOwner = null, LeaseUntil = null, UpdatedAt = DateTimeOffset.UtcNow }, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var terminal = job.Attempts >= job.MaxAttempts;
                    await store.UpdateJobAsync(job with
                    {
                        State = terminal ? JobState.DeadLetter : JobState.Queued,
                        Error = ex.Message,
                        LeaseOwner = null,
                        LeaseUntil = null,
                        ScheduledAt = DateTimeOffset.UtcNow.AddSeconds(terminal ? 0 : Math.Pow(2, job.Attempts)),
                        UpdatedAt = DateTimeOffset.UtcNow
                    }, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex) { logger.LogError(ex, "Scan worker iteration failed"); await Task.Delay(2000, stoppingToken); }
        }
    }

    /// <summary>
    /// Beat the heartbeat whenever the recorded progress of the running scan or job changes, checked
    /// every 30 seconds until the returned handle is disposed.
    /// </summary>
    private CancelOnDispose WatchProgress(Func<CancellationToken, Task<string?>> readProgress, string activity, CancellationToken stoppingToken)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _ = Task.Run(async () =>
        {
            string? last = null;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            try
            {
                while (await timer.WaitForNextTickAsync(stop.Token))
                {
                    var progress = await readProgress(stop.Token);
                    if (progress is not null && progress != last) { last = progress; heartbeat.Working(activity); }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception exception)
            {
                if (logger.IsEnabled(LogLevel.Debug)) logger.LogDebug(exception, "Progress watch for {Activity} ended", activity);
            }
        }, CancellationToken.None);
        return new CancelOnDispose(stop);
    }

    private sealed class CancelOnDispose(CancellationTokenSource source) : IDisposable
    {
        public void Dispose() { source.Cancel(); source.Dispose(); }
    }
}

public partial class Program;

public static class AdminTokenPolicy
{
    private static readonly string[] KnownPlaceholders =
        ["change-me", "changeme", "replace", "example", "secret", "password", "ludarium"];

    public static bool IsAcceptableConfiguration(string? configuredToken) =>
        configuredToken is { Length: >= 32 } &&
        !KnownPlaceholders.Any(placeholder => configuredToken.Contains(placeholder, StringComparison.OrdinalIgnoreCase));

    public static bool IsScopedPlayerRead(string? path) =>
        path?.StartsWith("/api/v1/play-sessions/", StringComparison.Ordinal) == true &&
        (path.EndsWith("/content", StringComparison.Ordinal) ||
         path.EndsWith("/firmware", StringComparison.Ordinal) ||
         path.EndsWith("/cheats", StringComparison.Ordinal) ||
         path.EndsWith("/settings", StringComparison.Ordinal) ||
         path.Contains("/data/", StringComparison.Ordinal));

    /// <summary>The single credential of a well-formed <c>Bearer</c> header, or null.</summary>
    public static string? BearerValue(string? authorization)
    {
        if (authorization is null || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        var supplied = authorization[7..];
        return string.IsNullOrWhiteSpace(supplied) || supplied.Any(char.IsWhiteSpace) ? null : supplied;
    }

    public static bool Authorizes(string? authorization, string configuredToken)
    {
        if (string.IsNullOrWhiteSpace(configuredToken) || string.IsNullOrWhiteSpace(authorization) ||
            !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        var supplied = authorization[7..];
        if (string.IsNullOrWhiteSpace(supplied) || supplied.Any(char.IsWhiteSpace)) return false;
        var actual = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(supplied));
        var expected = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(configuredToken));
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}

public static class StaticAssetContentTypes
{
    public static Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider Create()
    {
        var provider = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
        // EmulatorJS stable releases package each local core as a .data payload. ASP.NET does not
        // know that extension by default and would otherwise return 404, triggering an unsafe CDN
        // fallback even though the checksum-pinned core is present in the image.
        provider.Mappings[".data"] = "application/octet-stream";
        return provider;
    }
}

public sealed record UpdateGameData(GameDataMetadataInput Metadata, long ExpectedVersion);

public sealed record UploadGameData(GameDataKind Kind, string Name, string FileName, string? Emulator,
    string? Device, string? Notes, long ExpectedVersion)
{
    public const string HeaderName = "X-Ludarium-Game-Data";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public static UploadGameData Parse(IHeaderDictionary headers)
    {
        if (!headers.TryGetValue(HeaderName, out var values) || values.Count != 1 ||
            string.IsNullOrWhiteSpace(values[0]) || values[0]!.Length > 8192)
            throw new GameDataVaultValidationException("Game-data upload metadata is missing or too large.");
        try
        {
            var json = Convert.FromBase64String(values[0]!);
            return JsonSerializer.Deserialize<UploadGameData>(json, JsonOptions)
                ?? throw new GameDataVaultValidationException("Game-data upload metadata is invalid.");
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            throw new GameDataVaultValidationException("Game-data upload metadata is invalid.");
        }
    }
}

public partial class Program
{
    private static readonly System.Text.Json.JsonSerializerOptions WishlistJsonOptions = new(System.Text.Json.JsonSerializerDefaults.Web);

    public static IReadOnlyList<WishlistInput> ParseWishlistImport(string text, string? format)
    {
        if (format?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
        {
            var items = System.Text.Json.JsonSerializer.Deserialize<List<WishlistItem>>(text, WishlistJsonOptions) ?? [];
            return items.Where(item => !string.IsNullOrWhiteSpace(item.Title)).Select(item => new WishlistInput(null, item.Title, item.Platform, item.Priority, item.Notes,
                item.Status, item.DesiredPrice, item.CurrentPrice, item.Currency, item.StoreName, item.StoreUrl, item.Edition, item.Region, item.ReleaseDate,
                item.ExternalProvider, item.ExternalId, item.ArtworkUrl)).ToArray();
        }
        if (format?.Contains("csv", StringComparison.OrdinalIgnoreCase) == true)
        {
            var rows = text.Replace("\r", "", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(ParseCsvRow).ToArray();
            if (rows.Length == 0) return [];
            var header = rows[0].Select((value, index) => new { value, index }).ToDictionary(item => item.value, item => item.index, StringComparer.OrdinalIgnoreCase);
            string? Value(string[] row, string name) => header.TryGetValue(name, out var index) && index < row.Length ? row[index] : null;
            return rows.Skip(1).Where(row => !string.IsNullOrWhiteSpace(Value(row, "title"))).Select(row => new WishlistInput(null, Value(row, "title")!.Trim(), Value(row, "platform"),
                Enum.TryParse<WishlistPriority>(Value(row, "priority"), true, out var priority) ? priority : WishlistPriority.Normal, Value(row, "notes"),
                Enum.TryParse<WishlistStatus>(Value(row, "status"), true, out var status) ? status : WishlistStatus.Interested,
                decimal.TryParse(Value(row, "desiredPrice"), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var desired) ? desired : null,
                decimal.TryParse(Value(row, "currentPrice"), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var current) ? current : null,
                Value(row, "currency"), Value(row, "store"), null, Value(row, "edition"), Value(row, "region"))).ToArray();
        }
        return text.Replace("\r", "", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(title => new WishlistInput(null, title, null, WishlistPriority.Normal, null)).ToArray();
    }

    private static string[] ParseCsvRow(string line)
    {
        var values = new List<string>(); var value = new System.Text.StringBuilder(); var quoted = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (character == '"' && quoted && index + 1 < line.Length && line[index + 1] == '"') { value.Append(character); index++; }
            else if (character == '"') quoted = !quoted;
            else if (character == ',' && !quoted) { values.Add(value.ToString()); value.Clear(); }
            else value.Append(character);
        }
        values.Add(value.ToString()); return values.ToArray();
    }
}
