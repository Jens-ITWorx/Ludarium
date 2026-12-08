using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Ludarium.Application;
using Ludarium.Domain;
using Ludarium.Infrastructure;
using Ludarium.Api;
using Yarp.ReverseProxy.Forwarder;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(options => options.IncludeScopes = true);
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
        await context.HttpContext.Response.WriteAsJsonAsync(new { title = "Request rate limit reached", status = 429 }, cancellationToken);
    };
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        var address = context.Connection.RemoteIpAddress?.ToString() ?? "local";
        var profile = ApiRateLimits.For(context.Request.Method, context.Request.Path);
        return RateLimitPartition.GetFixedWindowLimiter($"{address}:{profile.Partition}", _ => new FixedWindowRateLimiterOptions
        { PermitLimit = profile.PermitLimit, Window = profile.Window, QueueLimit = 0 });
    });
});
var connection = builder.Configuration.GetConnectionString("Ludarium") ?? builder.Configuration["LUDARIUM_DATABASE:CONNECTIONSTRING"];
if (string.IsNullOrWhiteSpace(connection) && builder.Environment.IsDevelopment())
    connection = "Host=localhost;Database=ludarium;Username=ludarium;Password=ludarium";
if (string.IsNullOrWhiteSpace(connection))
    throw new InvalidOperationException("A Ludarium PostgreSQL connection string is required.");
builder.Services.AddLudariumInfrastructure(connection, builder.Configuration["LUDARIUM_EXPORTS"]);
builder.Services.AddHostedService<ScanWorker>();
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
builder.Services.AddSingleton<INativeLaunchResolver, DolphinLaunchResolver>();
builder.Services.AddSingleton<NativeLaunchResolvers>();

var configuredAdminToken = builder.Configuration["LUDARIUM_ADMIN_TOKEN"];
if (!builder.Environment.IsDevelopment() && !AdminTokenPolicy.IsAcceptableConfiguration(configuredAdminToken))
    throw new InvalidOperationException("LUDARIUM_ADMIN_TOKEN must be a non-placeholder secret of at least 32 characters.");
var app = builder.Build();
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
    if (!string.IsNullOrEmpty(configuredAdminToken) && context.Request.Path.StartsWithSegments("/api") && !scopedPlayerRead &&
        !AdminTokenPolicy.Authorizes(context.Request.Headers.Authorization.ToString(), configuredAdminToken))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new { title = "Authentication required", status = 401 });
    }
    else await next();
    // A body the framework could not bind is answered with 400 and nothing else: no field name, no
    // hint at what was expected, while every refusal Ludarium writes itself carries a message. Only
    // an answer that wrote nothing at all is filled in here.
    if (context.Response is { StatusCode: StatusCodes.Status400BadRequest, HasStarted: false } &&
        context.Request.Path.StartsWithSegments("/api"))
        await context.Response.WriteAsJsonAsync(new
        {
            title = "The request could not be read",
            status = 400,
            message = "A field is missing, has the wrong type, or names a value this API does not define. "
                + "Compare the request with the contract at /api/v1/openapi/v1.json.",
        });
    var routineArtworkRead = HttpMethods.IsGet(context.Request.Method) && context.Request.Path.Value?.Contains("/artwork", StringComparison.OrdinalIgnoreCase) == true && context.Response.StatusCode < 400;
    var routineNativePlayerRead = context.Response.StatusCode < 400 &&
        NativeRemotePlayerRegistry.All.Any(player => context.Request.Path.StartsWithSegments(player.ProxyPath));
    if (!routineArtworkRead && !routineNativePlayerRead && app.Logger.IsEnabled(LogLevel.Information))
        app.Logger.LogInformation("HTTP {Method} {Path} completed {StatusCode} in {ElapsedMilliseconds} ms",
            context.Request.Method, context.Request.Path.Value, context.Response.StatusCode,
            System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
});
app.MapOpenApi("/api/v1/openapi/{documentName}.json");
app.MapHealthChecks("/health/live");
app.MapGet("/health/ready", async (ILudariumStore store, CancellationToken ct) =>
{
    try
    {
        var schemaVersion = await store.GetSchemaVersionAsync(ct);
        return schemaVersion == PostgresStore.CurrentSchemaVersion
            ? Results.Ok(new { status = "ready" })
            : Results.Problem(title: "Database is not ready", detail: "The database schema is not current.", statusCode: 503);
    }
    catch (Exception) { return Results.Problem(title: "Database is not ready", detail: "The database connection is unavailable.", statusCode: 503); }
});

var api = app.MapGroup("/api/v1");
var automaticBrowserRestoreCores = BrowserGameDataPolicy.AutomaticRestoreCores;
static object FirmwareDto(FirmwareAsset asset) => new
{
    asset.Id,
    asset.Platform,
    asset.Slot,
    asset.Kind,
    asset.FileName,
    asset.Length,
    sha256Prefix = asset.Sha256[..12],
    asset.Selected,
    asset.CreatedAt,
    asset.UpdatedAt,
    asset.Version
};
api.MapGet("/system/capabilities", (IGameDiscoveryService discovery, IGameProviderHub providers) => Results.Ok(new
{
    offlineCore = true,
    telemetry = false,
    sourceMutation = false,
    executableLaunch = false,
    browserPlay = new
    {
        provider = "Ludarium EmulatorJS",
        bundled = true,
        perGameDetection = true,
        sourceStreaming = true,
        explicitActionRequired = true,
        releaseQualified = BrowserPlayPolicy.DescribePlatforms().Where(platform => platform.ReleaseQualified)
            .Select(platform => new { platform = platform.Platform, core = platform.Core, extensions = platform.Extensions.Order().ToArray() }),
        bundledNotReleaseQualified = BrowserPlayPolicy.DescribePlatforms().Where(platform => !platform.ReleaseQualified)
            .Select(platform => new { platform = platform.Platform, core = platform.Core, extensions = platform.Extensions.Order().ToArray() }),
        // Container formats Ludarium can deliver but has not proven in the real core. They are named
        // so the interface can explain them exactly, and they stay unavailable until a fixture passes.
        deliverableNotReleaseQualified = BrowserPlayPolicy.DescribePlatforms()
            .Where(platform => platform.CandidateExtensions is { Count: > 0 })
            .Select(platform => new { platform = platform.Platform, core = platform.Core, extensions = platform.CandidateExtensions!.Order().ToArray() })
    },
    collections = true,
    smartCollections = true,
    tags = true,
    personalGameState = true,
    gameRelationships = true,
    richMedia = new { externalHttps = true, appOwnedUploads = true, sourceLibraryMutation = false },
    gameDataVault = new { saves = true, saveStates = true, immutableRevisions = true, automaticBrowserRestore = automaticBrowserRestoreCores, nativeRemotePlayerCapture = NativeRemotePlayerRegistry.All.Select(player => player.Key).ToArray(), maximumUploadBytes = GameDataVaultFileStore.MaximumBytes, sourceLibrarySync = false },
    cheats = new
    {
        automaticExactTitleMatching = true,
        provider = GameCheatCatalog.Source,
        version = GameCheatCatalog.Version,
        license = "CC-BY-SA-4.0",
        browserPlatforms = GameCheatCatalog.BrowserPlatforms,
        activationRequiresPlayerAction = true,
        nativeRemotePlayers = false
    },
    achievements = providers.DescribeProviders().Any(provider => provider.Capabilities.Contains("achievements")),
    metadataProviders = providers.DescribeProviders(),
    wishlist = new
    {
        onlineDiscovery = discovery.Configured,
        discoveryProvider = discovery.Configured ? "RAWG" : null,
        manualPriceTracking = true,
        automaticRetailPrices = false,
        localArtworkUpload = true,
        scanReconciliation = true
    },
    formats = new[]
    {
        new { id="ines", level="header-mapper-layout", supported=true, version="2" }, new { id="snes", level="checksum-header-metadata", supported=true, version="1" },
        new { id="gb-gbc", level="logo-header-metadata", supported=true, version="1" }, new { id="gba", level="logo-header-metadata", supported=true, version="2" },
        new { id="nds", level="logo-header-metadata", supported=true, version="1" }, new { id="n64", level="byte-order-header-metadata", supported=true, version="1" },
        new { id="sega-cartridge", level="header-metadata", supported=true, version="1" },
        new { id="cue", level="references", supported=true, version="1" }, new { id="m3u", level="ordered-references", supported=true, version="1" },
        new { id="iso9660-playstation", level="root-directory-system-config", supported=true, version="1" },
        new { id="psp-cso", level="container-signature", supported=true, version="1" },
        new { id="switch-xci-pfs0", level="container-signature", supported=true, version="1" },
        new { id="pe", level="headers-architecture-version-resources", supported=true, version="2" }, new { id="msi", level="summary-property-media-file-relations", supported=true, version="2" },
        new { id="zip", level="bounded-central-directory", supported=true, version="1" },
        new { id="7z", level="bounded-header-enumeration", supported=true, version="1" }
    }
}));
api.MapGet("/system/remote-players", async (IFirmwareStore firmware, SwitchRuntimeProvisioner switchRuntime,
    NativeRemotePlayerRuntimes runtimes, CancellationToken ct) =>
{
    var prodKeys = await firmware.GetSelectedFirmwareAssetAsync("switch", "prod-keys", ct);
    var titleKeys = await firmware.GetSelectedFirmwareAssetAsync("switch", "title-keys", ct);
    var players = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
    foreach (var runtime in runtimes.All)
    {
        var player = runtime.Player;
        // Switch is the only player that additionally needs operator-supplied keys and a
        // provisioned key root before it can start anything.
        var provisioned = player.Key != "switch" || switchRuntime.Configured;
        var keysReady = player.Key != "switch" || prodKeys is not null;
        var status = runtime.Configured && provisioned
            ? await runtime.Control.GetStatusAsync(ct)
            : new NativeRemotePlayerRuntimeStatus(false, false, null);
        players[player.Key] = new
        {
            key = player.Key,
            configured = runtime.Configured && provisioned,
            reachable = status.Reachable,
            running = status.Running,
            url = runtime.Proxy.ExternalPlayer?.ToString(),
            emulator = player.Emulator,
            platforms = player.Platforms,
            sourceLibraryReadOnly = true,
            exactGameLaunch = runtime.Control.Configured,
            embeddedAvailable = runtime.Configured && provisioned,
            supportsSavestates = player.SupportsSavestates,
            automaticRestore = status.Reachable && status.SaveDataSupported,
            saveMode = player.SaveMode,
            prodKeysConfigured = player.Key == "switch" ? prodKeys is not null : (bool?)null,
            titleKeysConfigured = player.Key == "switch" ? titleKeys is not null : (bool?)null,
            message = !runtime.Proxy.Configured || !provisioned
                ? $"Enable the optional isolated {player.Emulator} deployment profile for {string.Join(" and ", player.Platforms)} remote play."
                : !keysReady
                    ? "Upload your own prod.keys in Settings before opening the isolated Switch player."
                    : !runtime.Control.Configured
                        ? $"The embedded player is ready, but exact-title control is not configured. Complete the deterministic {player.Emulator} runtime gate."
                        : !status.Reachable
                            ? $"The isolated {player.Emulator} runtime is configured but is not answering its control endpoint."
                            : $"Linked titles launch directly in isolated {player.Emulator}; native saves persist in app-owned storage."
        };
    }
    return Results.Ok(players);
});
app.MapNativeRemotePlayers(api);

api.MapGet("/system/status", async (ILudariumStore store, CancellationToken ct) =>
{
    var summary = await store.GetDashboardSummaryAsync(ct);
    return Results.Ok(new
    {
        version = ReleaseIdentity.Version,
        schemaVersion = PostgresStore.CurrentSchemaVersion,
        summary.Libraries,
        summary.Artifacts,
        summary.PresentArtifacts,
        summary.Games,
        summary.Releases,
        summary.Bundles,
        summary.TotalBytes,
        summary.HashedArtifacts,
        summary.RecognizedArtifacts,
        summary.UnknownArtifacts,
        summary.MissingArtifacts,
        summary.DuplicateArtifacts,
        summary.DuplicateBytes,
        summary.OpenReviews,
        summary.OpenReviewRecords,
        summary.ArtworkNeedingReview,
        summary.CriticalFindings,
        summary.ActiveScans,
        summary.RootsRequiringAttention,
        summary.ExcludedSupportGames,
        summary.UnresolvedGameCandidates,
        summary.LastFullScanAt,
        summary.LastIncrementalScanAt,
        summary.CatalogImportedWithoutScan,
        summary.ConfidencePercent
    });
});
api.MapGet("/system/metrics", async (ILudariumStore store, CancellationToken ct) =>
{
    var jobsTask = store.ListJobsAsync(ct);
    var scansTask = store.ListScansAsync(ct);
    var reviewTask = store.ListReviewGroupsAsync(ReviewState.Open, ct);
    var artworkTask = store.ListArtworkNeedingReviewAsync(ct);
    var providersTask = store.ListProviderSnapshotsAsync(ct);
    await Task.WhenAll(jobsTask, scansTask, reviewTask, artworkTask, providersTask);
    var jobs = await jobsTask; var scans = await scansTask; var reviews = await reviewTask;
    var artwork = await artworkTask; var providers = await providersTask;
    var completedScans = scans.Where(scan => scan.State == ScanState.Completed && scan.StartedAt is not null && scan.FinishedAt is not null).ToArray();
    return Results.Ok(new
    {
        capturedAt = DateTimeOffset.UtcNow,
        jobs = new { queued = jobs.Count(job => job.State == JobState.Queued), active = jobs.Count(job => job.State == JobState.Leased), failed = jobs.Count(job => job.State is JobState.Failed or JobState.DeadLetter), total = jobs.Count },
        scans = new { active = scans.Count(scan => scan.State is ScanState.Discovering or ScanState.Processing or ScanState.Verifying), failed = scans.Count(scan => scan.State == ScanState.Failed), averageItemsPerSecond = completedScans.Length == 0 ? 0 : Math.Round(completedScans.Average(scan => scan.ItemsCompleted / Math.Max(1, (scan.FinishedAt!.Value - scan.StartedAt!.Value).TotalSeconds)), 2) },
        review = new { groups = reviews.Count, items = reviews.Sum(group => group.Count), estimatedBytes = reviews.Sum(group => group.EstimatedBytes) },
        artwork = new { needingReview = artwork.Count, averageQuality = artwork.Count == 0 ? 100 : Math.Round(artwork.Average(item => item.QualityScore), 2) },
        providers = new { configured = providers.Count, degraded = providers.Count(provider => provider.State is "Degraded" or "Offline" || provider.ExpiresAt <= DateTimeOffset.UtcNow), lastSuccessfulSync = providers.Where(provider => provider.LastSuccessfulSyncAt is not null).Select(provider => provider.LastSuccessfulSyncAt).OrderDescending().FirstOrDefault() }
    });
});
api.MapGet("/system/storage", (ILudariumStore store, CancellationToken ct) => store.GetStorageSummaryAsync(ct));
api.MapGet("/system/health", (ILudariumStore store, CancellationToken ct) => store.GetHealthSummaryAsync(ct));
api.MapGet("/system/playability", (ILudariumStore store, CancellationToken ct) => store.GetPlayabilitySummaryAsync(ct));
api.MapGet("/system/settings", (ILudariumStore store, CancellationToken ct) => store.GetOperationalSettingsAsync(ct));
api.MapGet("/system/cheats", (GameCheatCatalog cheats, CancellationToken ct) => cheats.StatusAsync(ct));
api.MapPost("/system/cheats/refresh", (GameCheatCatalog cheats, CancellationToken ct) => cheats.RefreshAsync(ct));
api.MapPut("/system/settings", async (UpdateOperationalSettings request, ILudariumStore store, CancellationToken ct) =>
{
    try
    {
        var settings = new OperationalSettings(request.ReviewRetentionDays, request.AuditRetentionDays, request.ExportRetentionDays,
            request.DefaultPageSize, request.DefaultScanMode, request.ExpectedVersion, DateTimeOffset.UtcNow);
        return Results.Ok(await store.SaveOperationalSettingsAsync(settings, request.ExpectedVersion, ct));
    }
    catch (ConcurrencyException exception) { return Results.Conflict(new { title = "Settings changed", detail = exception.Message, status = 409 }); }
});

api.MapGet("/libraries", (ILudariumStore store, CancellationToken ct) => store.ListLibrariesAsync(ct));
api.MapGet("/libraries/health", (ILudariumStore store, CancellationToken ct) => store.ListLibraryHealthAsync(ct));
api.MapPost("/libraries", async (CreateLibrary request, ILudariumStore store, CancellationToken ct) =>
{
    var root = LibraryRoot.Create(request.Name, request.Path, request.Kind, request.Recursive, request.HashPolicy, request.InspectArchives, request.MaxConcurrency);
    await store.UpsertLibraryAsync(root, ct); return Results.Created($"/api/v1/libraries/{root.Id}", root);
});
api.MapGet("/libraries/{id:guid}", async (Guid id, ILudariumStore store, CancellationToken ct) =>
    await store.GetLibraryAsync(id, ct) is { } root ? Results.Ok(root) : Results.NotFound());
api.MapPatch("/libraries/{id:guid}", async (Guid id, UpdateLibrary request, ILudariumStore store, CancellationToken ct) =>
{
    var root = await store.GetLibraryAsync(id, ct); if (root is null) return Results.NotFound();
    if (root.Version != request.ExpectedVersion) return Results.Conflict(new { title = "The library changed after it was loaded." });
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
        return Results.BadRequest(new { message = ScanRequests.UnknownModeMessage });
    var scan = await scans.RequestAsync(id, mode, http.Request.Headers["Idempotency-Key"].FirstOrDefault(), ct);
    return Results.Accepted($"/api/v1/scans/{scan.Id}", scan);
});
api.MapGet("/scans", (ILudariumStore store, CancellationToken ct) => store.ListScansAsync(ct));
api.MapGet("/scans/{id:guid}", async (Guid id, ILudariumStore store, CancellationToken ct) => await store.GetScanAsync(id, ct) is { } scan ? Results.Ok(scan) : Results.NotFound());
api.MapPost("/scans/{id:guid}/cancel", async (Guid id, IScanCoordinator scans, CancellationToken ct) => { await scans.CancelAsync(id, ct); return Results.Accepted(); });
api.MapPost("/scans/{id:guid}/pause", async (Guid id, ILudariumStore store, CancellationToken ct) =>
{
    var scan = await store.GetScanAsync(id, ct); if (scan is null) return Results.NotFound();
    if (scan.State is ScanState.Discovering or ScanState.Processing) await store.UpdateScanAsync(scan with { State = ScanState.Paused, Stage = "Paused" }, ct);
    return Results.Accepted();
});
api.MapPost("/scans/{id:guid}/resume", async (Guid id, ILudariumStore store, CancellationToken ct) =>
{
    var scan = await store.GetScanAsync(id, ct); if (scan is null) return Results.NotFound();
    if (scan.State == ScanState.Paused) await store.UpdateScanAsync(scan with { State = ScanState.Discovering, Stage = "Resuming discovery" }, ct);
    return Results.Accepted();
});
api.MapPost("/scans/{id:guid}/retry", async (Guid id, ILudariumStore store, IScanCoordinator scans, CancellationToken ct) =>
{
    var scan = await store.GetScanAsync(id, ct); if (scan is null) return Results.NotFound();
    if (scan.State is not (ScanState.Failed or ScanState.Cancelled)) return Results.Conflict(new { title = "Only failed or cancelled scans can be retried." });
    var retry = await scans.RequestAsync(scan.LibraryId, scan.Mode, $"retry:{id:N}:{DateTimeOffset.UtcNow:O}", ct);
    return Results.Accepted($"/api/v1/scans/{retry.Id}", retry);
});
api.MapGet("/artifacts", (string? q, int? page, int? pageSize, ILudariumStore store, CancellationToken ct) => store.SearchArtifactsAsync(q, page ?? 1, pageSize ?? 50, ct));
api.MapGet("/artifacts/{id:guid}", async (Guid id, ILudariumStore store, CancellationToken ct) => await store.GetArtifactDetailsAsync(id, ct) is { } details ? Results.Ok(details) : Results.NotFound());
api.MapGet("/artifacts/duplicates", (ILudariumStore store, CancellationToken ct) => store.GetDuplicatesAsync(ct));
api.MapGet("/artifacts/{id:guid}/archive-members", (Guid id, ILudariumStore store, CancellationToken ct) => store.ListArchiveMembersAsync(id, ct));
api.MapGet("/bundles", (ILudariumStore store, CancellationToken ct) => store.ListBundlesAsync(ct));
api.MapGet("/review-items", (ReviewState? state, string? reason, int? page, int? pageSize, ILudariumStore store, CancellationToken ct) => store.SearchReviewsAsync(state, reason, page ?? 1, pageSize ?? 50, ct));
api.MapGet("/review-groups", (ReviewState? state, ILudariumStore store, CancellationToken ct) => store.ListReviewGroupsAsync(state ?? ReviewState.Open, ct));
api.MapGet("/review-group-items", (ReviewState? state, string? category, string? q, string? library,
    string? platform, Severity? severity, DateTimeOffset? since, ReviewGroupOrder? order,
    int? page, int? pageSize, ILudariumStore store, CancellationToken ct) =>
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
        Page = page ?? 1,
        PageSize = pageSize ?? 50
    }, ct));
api.MapPost("/review-groups/resolve", async (ResolveReviewGroup request, ILudariumStore store, CancellationToken ct) =>
{
    try { return Results.Ok(await store.ResolveReviewGroupAsync(request.Ids, request.ExpectedCount, request.Resolution, "local-admin", ct)); }
    catch (ConcurrencyException exception) { return Results.Conflict(new { title = exception.Message }); }
});
api.MapPost("/review-groups/defer", async (ResolveReviewGroup request, ILudariumStore store, CancellationToken ct) =>
{
    try { return Results.Ok(await store.DeferReviewGroupAsync(request.Ids, request.ExpectedCount, request.Resolution, "local-admin", ct)); }
    catch (ConcurrencyException exception) { return Results.Conflict(new { title = exception.Message }); }
});
api.MapPost("/review-groups/reopen", async (ReopenReviewGroup request, ILudariumStore store, CancellationToken ct) =>
{
    try { return Results.Ok(await store.ReopenReviewGroupAsync(request.Ids, request.ExpectedCount, request.SourceState, request.Resolution, "local-admin", ct)); }
    catch (ConcurrencyException exception) { return Results.Conflict(new { title = exception.Message }); }
    catch (ArgumentException exception) { return Results.BadRequest(new { title = exception.Message }); }
});
api.MapPost("/review-groups/apply", async (ApplyReviewGroupAction request, ILudariumStore store, CancellationToken ct) =>
{
    try { return Results.Ok(await store.ApplyReviewGroupActionAsync(request.Ids, request.ExpectedCount, request.Action, request.Platform, request.PathPattern, "local-admin", ct)); }
    catch (ConcurrencyException exception) { return Results.Conflict(new { title = exception.Message }); }
    catch (ArgumentException exception) { return Results.BadRequest(new { title = exception.Message }); }
});
api.MapPost("/review-operations/{id:guid}/undo", async (Guid id, ILudariumStore store, CancellationToken ct) => { await store.UndoReviewOperationAsync(id, "local-admin", ct); return Results.NoContent(); });
api.MapPost("/review-items/{id:guid}/resolve", async (Guid id, ResolveReview request, ILudariumStore store, CancellationToken ct) =>
{
    try { return Results.Ok(await store.ResolveReviewAsync(id, request.Resolution, "local-admin", ct)); }
    catch (ConcurrencyException exception) { return Results.Conflict(new { title = exception.Message }); }
    catch (ArgumentException exception) { return Results.BadRequest(new { title = exception.Message }); }
});
api.MapPost("/review-items/{id:guid}/defer", async (Guid id, ILudariumStore store, CancellationToken ct) =>
{
    try { return Results.Ok(await store.SetReviewStateAsync(id, ReviewState.Deferred, "local-admin", ct)); }
    catch (ConcurrencyException exception) { return Results.Conflict(new { title = exception.Message }); }
});
api.MapPost("/review-items/{id:guid}/reopen", async (Guid id, ILudariumStore store, CancellationToken ct) =>
{
    try { return Results.Ok(await store.SetReviewStateAsync(id, ReviewState.Open, "local-admin", ct)); }
    catch (ConcurrencyException exception) { return Results.Conflict(new { title = exception.Message }); }
});
api.MapPost("/resolutions/{id:guid}/undo", async (Guid id, ILudariumStore store, CancellationToken ct) => { await store.UndoResolutionAsync(id, "local-admin", ct); return Results.Ok(); });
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
    catch (ResourceConflictException ex) { return Results.Conflict(new { title = ex.Message }); }
    catch (ArgumentException ex) { return Results.BadRequest(new { title = ex.Message }); }
});
api.MapPut("/wishlist/{id:guid}", async (Guid id, UpdateWishlistItem request, ILudariumStore store, CancellationToken ct) =>
{
    try { return Results.Ok(await store.UpdateWishlistItemAsync(id, request.Item, request.ExpectedVersion, "local-admin", ct)); }
    catch (KeyNotFoundException) { return Results.NotFound(); }
    catch (ResourceConflictException ex) { return Results.Conflict(new { title = ex.Message }); }
    catch (ConcurrencyException ex) { return Results.Conflict(new { title = ex.Message }); }
    catch (ArgumentException ex) { return Results.BadRequest(new { title = ex.Message }); }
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
    catch (ArtworkValidationException ex) { return Results.BadRequest(new { title = ex.Message }); }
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
    catch (ConcurrencyException ex) { return Results.Conflict(new { title = ex.Message }); }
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
    catch (ConcurrencyException ex) { return Results.Conflict(new { title = "The game changed", detail = ex.Message, status = 409 }); }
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
            return Results.Conflict(new { title = "The revision id is already in use." });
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
api.MapGet("/games/{id:guid}/play-capability", (Guid id, IBrowserPlayService service, CancellationToken ct) =>
    service.GetCapabilityAsync(id, ct));
api.MapGet("/games/play-capabilities", async (string? ids, IBrowserPlayService service, CancellationToken ct) =>
{
    var requested = (ids ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (requested.Length is 0 or > 50 || requested.Any(value => !Guid.TryParse(value, out _)))
        return Results.BadRequest(new { message = "Supply between 1 and 50 valid game ids." });
    var gameIds = requested.Select(Guid.Parse).Distinct().ToArray();
    var capabilities = await Task.WhenAll(gameIds.Select(id => service.GetCapabilityAsync(id, ct)));
    return Results.Ok(capabilities);
});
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
            ? FirmwareDto(selected) : null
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
    return Results.Ok(FirmwareDto(uploaded));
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
        return Results.BadRequest(new { title = "Only Save and SaveState data are accepted." });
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
        return Results.BadRequest(new { title = "Only Save and SaveState data are accepted." });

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
    if (!allowed.Contains(field) || string.IsNullOrWhiteSpace(request.Value)) return Results.BadRequest(new { title = "Unsupported or empty metadata field." });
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
    var accepted = candidate is not null || selectedArtwork is not null && ArtworkQuality.MatchesRetailProfile(selectedArtwork, platform);
    if (accepted && await artworkStore.OpenAsync(id, ct, selectedArtwork?.Id,
        fallbackToCurrent: candidate is null && selectedArtwork is null && platform is null) is { } uploaded)
    {
        return Results.Stream(uploaded.Content, uploaded.ContentType, enableRangeProcessing: true, entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"uploaded-{uploaded.Length}\""));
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
    if (selected is not null && await artworkStore.OpenAsync(id, ct, selected.Id, fallbackToCurrent: false) is { } uploaded)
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
    try { await store.SelectGameArtworkAsync(id, artworkId, ct); return Results.NoContent(); }
    catch (KeyNotFoundException) { return Results.NotFound(); }
});
api.MapGet("/artwork/review", (ILudariumStore store, CancellationToken ct) => store.ListArtworkNeedingReviewAsync(ct));
api.MapGet("/artwork/review-items", (ILudariumStore store, CancellationToken ct) => store.ListArtworkReviewItemsAsync(ct));
api.MapPost("/games/artwork/enrich", async (ILudariumStore store, CancellationToken ct) =>
    Results.Accepted("/api/v1/jobs", await store.EnqueueJobAsync("ArtworkEnrichment", "{}", $"artwork:platform-retail-v3:{DateTimeOffset.UtcNow:yyyyMMddHH}", ct)));
api.MapGet("/jobs", (ILudariumStore store, CancellationToken ct) => store.ListJobsAsync(ct));
api.MapGet("/providers", (ILudariumStore store, CancellationToken ct) => store.ListProviderSnapshotsAsync(ct));
api.MapPost("/games/metadata/enrich", async (ILudariumStore store, CancellationToken ct) =>
    Results.Accepted("/api/v1/jobs", await store.EnqueueJobAsync("MetadataEnrichment", "{}", $"metadata:{DateTimeOffset.UtcNow:yyyyMMddHH}", ct)));
api.MapPost("/jobs/{id:guid}/cancel", async (Guid id, ILudariumStore store, CancellationToken ct) => { await store.RequestJobCancellationAsync(id, ct); return Results.Accepted(); });
api.MapPost("/jobs/{id:guid}/retry", async (Guid id, ILudariumStore store, CancellationToken ct) =>
{
    try { return Results.Accepted("/api/v1/jobs", await store.RetryJobAsync(id, ct)); }
    catch (ConcurrencyException exception) { return Results.Conflict(new { title = exception.Message }); }
});
// Scoping to the games actually on screen matters: the library used to load every release in the
// catalog on each search, page and filter change purely to label its tiles.
api.MapGet("/releases", async (Guid? gameId, string? ids, ILudariumStore store, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(ids)) return Results.Ok(await store.ListReleasesAsync(gameId, ct));
    var requested = ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (requested.Length > 200 || requested.Any(value => !Guid.TryParse(value, out _)))
        return Results.BadRequest(new { message = "Supply at most 200 valid game ids." });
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

var webRoot = Path.Combine(app.Environment.ContentRootPath, "wwwroot");
app.MapGet("/favicon.ico", () => Results.Redirect("/favicon.svg", permanent: true));
if (Directory.Exists(webRoot))
{
    app.UseDefaultFiles();
    app.UseStaticFiles(new StaticFileOptions { ContentTypeProvider = StaticAssetContentTypes.Create() });
    app.MapFallbackToFile("index.html");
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
public sealed record ApplyReviewGroupAction(IReadOnlyList<Guid> Ids, int ExpectedCount, ReviewBulkAction Action, string? Platform, string? PathPattern);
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
    int DefaultPageSize, ScanMode DefaultScanMode, long ExpectedVersion);

public sealed class ScanWorker(IServiceProvider services, ILogger<ScanWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = services.CreateScope(); var store = scope.ServiceProvider.GetRequiredService<ILudariumStore>();
                var coordinator = scope.ServiceProvider.GetRequiredService<IScanCoordinator>();
                var next = (await store.ListScansAsync(stoppingToken)).FirstOrDefault(x => x.State is ScanState.Queued or ScanState.Verifying or ScanState.Discovering or ScanState.Processing or ScanState.Cancelling);
                if (next is not null) { await coordinator.ExecuteAsync(next.Id, stoppingToken); continue; }
                var job = await store.LeaseJobAsync(Environment.MachineName, TimeSpan.FromMinutes(2), stoppingToken);
                if (job is null) { await Task.Delay(500, stoppingToken); continue; }
                if (job.Kind is not ("ArtworkEnrichment" or "MetadataEnrichment"))
                {
                    await store.UpdateJobAsync(job with { State = JobState.DeadLetter, Error = "No handler is registered for this job kind.", LeaseOwner = null, LeaseUntil = null, UpdatedAt = DateTimeOffset.UtcNow }, stoppingToken);
                    continue;
                }
                try
                {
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
                        await scope.ServiceProvider.GetRequiredService<GameArtworkEnricher>().EnrichAsync(games, releases, stoppingToken, progress);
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
         path.Contains("/data/", StringComparison.Ordinal));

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
