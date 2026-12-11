using Ludarium.Domain;

namespace Ludarium.Application;

public sealed class ConcurrencyException(string message) : Exception(message);

/// <summary>
/// What excluding a folder pattern would hide on the next scan. Every present artifact under the
/// pattern stops being enumerated, so anything that is not one of the previewed artifacts would be
/// reported missing; an exclusion is only applied when the previewed artifacts are all there is.
/// </summary>
/// <param name="PreviewedArtifacts">Present artifacts under the pattern that the previewed reviews concern.</param>
/// <param name="PresentArtifacts">All present artifacts under the pattern.</param>
/// <param name="RecognisedArtifacts">Present artifacts under the pattern, not previewed, with a known content type.</param>
/// <param name="UnreviewedUnknownArtifacts">Present unknown artifacts under the pattern that were not previewed.</param>
public sealed record FolderExclusionPreview(Guid LibraryId, string Pattern, long PreviewedArtifacts, long PresentArtifacts,
    long RecognisedArtifacts, long UnreviewedUnknownArtifacts)
{
    public bool Safe => PresentArtifacts == PreviewedArtifacts;
}

/// <summary>An exclusion refused because it would hide artifacts beyond the previewed ones.</summary>
public sealed class FolderExclusionConflictException(FolderExclusionPreview preview) : Exception(
    $"Excluding {preview.Pattern} would hide {preview.PresentArtifacts - preview.PreviewedArtifacts} more present artifact(s) " +
    $"({preview.RecognisedArtifacts} recognised, {preview.UnreviewedUnknownArtifacts} unknown without this review) that the next scan would " +
    "report missing. Exclude a narrower folder or classify those files first.")
{
    public FolderExclusionPreview Preview { get; } = preview;
}
public sealed class ResourceConflictException(string message) : Exception(message);
public sealed class SnapshotPreconditionException(string message) : Exception(message);

public sealed record Page<T>(IReadOnlyList<T> Items, int PageNumber, int PageSize, long Total);
public sealed record WishlistSummary(long Total, long HighPriority, long Upcoming, long PriceDrops, long Acquired);
public sealed record GameDiscoveryResult(string Provider, string ExternalId, string Title, string? Platform,
    DateTimeOffset? ReleaseDate, string? ArtworkUrl, string? StoreUrl);
public sealed record GameDiscoveryResponse(bool Configured, string Provider, IReadOnlyList<GameDiscoveryResult> Results, string? Message = null);
public sealed record GameCollectionInput(string Name, string? Description, CollectionKind Kind,
    CollectionRule? Rule, bool Pinned);
public sealed record GameUserStateInput(bool Favorite, GamePlayStatus Status, int? Rating,
    int? Difficulty, decimal? CompletionPercent, string? Notes, int PlayCount,
    DateTimeOffset? LastPlayedAt);
public sealed record GameRelationInput(GameRelationKind Kind, string Title, Guid? RelatedGameId,
    Guid? ArtifactId);
public sealed record GameMediaInput(GameMediaKind Kind, string Title, string? Location,
    string? Provider = null, string? ExternalId = null);
public sealed record PlatformDefinitionInput(string Id, string Name, string Category,
    string[] Aliases, bool Enabled);
public sealed record GameDataEntryInput(GameDataKind Kind, string Name, string? Emulator,
    string? Device, string? Notes);
public sealed record GameDataMetadataInput(string Name, string? Emulator, string? Device,
    string? Notes);
public sealed record MetadataFieldCandidate(string Field, string Value, string Provider,
    string ExternalId, Confidence Confidence, string SourceVersion);
public sealed record ProviderArtworkCandidate(string Url, string Role, string Provider,
    string ExternalId, Confidence Confidence);
public sealed record ProviderGameResult(string Provider, string ExternalId, string Title,
    string? Platform, IReadOnlyList<MetadataFieldCandidate> Fields,
    IReadOnlyList<ProviderArtworkCandidate> Artwork,
    GameAchievementProgress? AchievementProgress = null);
public sealed record ProviderDescriptor(string Id, string Name, bool Configured, string State,
    IReadOnlyList<string> Capabilities, bool RequiresInternet, string AttributionUrl,
    string? Message = null, DateTimeOffset? LastSuccessfulSyncAt = null);
public sealed record ProviderHubResult(int Games, int ProvidersQueried, int Matched,
    int ClaimsAdded, int ArtworkCandidates, int AchievementSnapshots, int ReviewItems, int Failed);
public sealed record ProviderValidationResult(string ProviderId, string Provider, string State,
    bool Configured, bool Reachable, bool FixtureMatched, string Message, DateTimeOffset CheckedAt);
public sealed record BrowserPlayLaunch(BrowserPlaySession Session, string Token);
public sealed record BrowserPlayContent(Stream Content, string FileName, long Length, string? Sha256);
public sealed record FirmwareContent(Stream Content, long Length, string Sha256);
public sealed record FirmwareRequirement(string Platform, string Slot, FirmwareAssetKind Kind,
    string Label, string RuntimeState, bool BrowserDelivery, long MaximumBytes,
    IReadOnlySet<string> Extensions);
public sealed record FirmwareStatus(FirmwareRequirement Requirement, FirmwareAsset? Asset);
public sealed record AuthorizedBrowserPlaySource(BrowserPlaySession Session, ArtifactDetails Details);
public sealed record PlatformSummary(string Platform, long Artifacts, long Bytes, long Games);
public sealed record PlatformPlayabilitySummary(string Platform, long Supported, long Ready, long Blocked);
public sealed record PlayabilitySummary(long Supported, long Ready, long Blocked, long Unsupported,
    IReadOnlyList<PlatformPlayabilitySummary> ByPlatform);
public sealed record DashboardSummary(long Libraries, long Artifacts, long PresentArtifacts, long Games,
    long Releases, long Bundles, long TotalBytes, long HashedArtifacts, long RecognizedArtifacts,
    long UnknownArtifacts, long MissingArtifacts, long DuplicateArtifacts, long DuplicateBytes,
    long OpenReviews, long CriticalFindings, long ActiveScans, long RootsRequiringAttention,
    long ExcludedSupportGames = 0, long UnresolvedGameCandidates = 0,
    DateTimeOffset? LastFullScanAt = null, DateTimeOffset? LastIncrementalScanAt = null,
    bool CatalogImportedWithoutScan = false, long OpenReviewRecords = 0,
    long ArtworkNeedingReview = 0)
{
    public decimal? ConfidencePercent => PresentArtifacts == 0 ? null
        : Math.Round((HashedArtifacts + RecognizedArtifacts) * 50m / PresentArtifacts, 1);
}
/// <summary>The counters behind <c>/system/metrics</c>, computed in the store instead of by loading
/// and counting whole lists. Each window matches the list the endpoint used to count: the newest 200
/// jobs, the newest 100 scans, the first 500 open review groups and the first 1000 artwork groups.</summary>
public sealed record SystemMetricsCounts(int QueuedJobs, int ActiveJobs, int FailedJobs, int TotalJobs,
    int ActiveScans, int FailedScans, double AverageScanItemsPerSecond, int ReviewGroups, long ReviewItems,
    long ReviewEstimatedBytes, int ArtworkNeedingReview, decimal AverageArtworkQuality);
public sealed record ArtifactDetails(Artifact Artifact, LibraryRoot Library, IReadOnlyList<Evidence> Evidence,
    IReadOnlyList<ArchiveMember> ArchiveMembers, IReadOnlyList<Bundle> Bundles,
    IReadOnlyList<Finding> Findings, IReadOnlyList<Artifact> Duplicates, ContentBlob? ContentBlob = null);
public sealed record NativeLaunchCandidate(Guid ArtifactId, string RelativePath, long Size, bool SourceReadOnly);
public sealed record StorageSummary(long TotalBytes, long DuplicateBytes, IReadOnlyList<PlatformSummary> Platforms,
    IReadOnlyList<LibraryStorageSummary> Libraries);
public sealed record LibraryStorageSummary(Guid LibraryId, string Name, long Artifacts, long Bytes, long Missing);
public sealed record HealthSummary(long Critical, long Warning, long Notice, long Unknown, long Missing,
    long IncompleteBundles, IReadOnlyList<Finding> RecentFindings, WorkerStatus? Worker = null, CatalogHealthSummary? Catalogs = null,
    DiskSpaceStatus? Disk = null);

/// <summary>The background worker as the health endpoint reports it.</summary>
/// <param name="State"><c>Starting</c>, <c>Idle</c>, <c>Working</c> or <c>Stalled</c>.</param>
public sealed record WorkerStatus(string State, string Activity, DateTimeOffset? LastProgressAt);
/// <summary>The exact scope of a bulk review decision.</summary>
/// <param name="AlreadyResolved">Reviews in the scope that are resolved already.</param>
public sealed record ReviewGroupPreview(int Reviews, int Artifacts, long Bytes, IReadOnlyList<string> Libraries,
    IReadOnlyList<string> Platforms, IReadOnlyList<string> SamplePaths, int AlreadyResolved);

/// <summary>One bulk review operation in the undo history.</summary>
public sealed record ReviewOperationSummary(Guid Id, string Resolution, string Actor, DateTimeOffset CreatedAt,
    DateTimeOffset? UndoneAt, ReviewBulkAction? BulkAction, string? ScopePattern, int Reviews);

/// <summary>What one retention pass removed.</summary>
public sealed record RetentionResult(long Reviews, long Resolutions, long Operations, long AuditEvents, int Exports = 0);

public static class RetentionPolicy
{
    /// <summary>
    /// Audit actions that carry provenance no other record keeps (who created a game or release, which
    /// records a merge combined, which covers the system retired), so retention never deletes them.
    /// </summary>
    public static readonly IReadOnlyList<string> ProtectedAuditActions = ["GameCreated", "ReleaseCreated", "GamesMerged", "ArtworkRetiredBySystem"];
}
public sealed record HashResult(string Sha256, string Sha1, string Crc32, long BytesRead);
public sealed record Classification(MediaType MediaType, string? Platform, Confidence Confidence,
    IReadOnlyList<Evidence> Evidence, bool Supported, string Capability);
public sealed record RootVerification(bool Exists, bool Readable, bool IsReadOnly, string Message, bool? HasEntries = null)
{
    public bool Available => Exists && Readable;
}
/// <param name="BackupIntervalHours">Hours between scheduled catalog backups; 0 turns scheduling off.</param>
/// <param name="BackupRetentionCount">How many scheduled and manual backups are kept.</param>
/// <param name="HashBacklogEnabled">Whether files a Quick scan left unhashed are hashed in the maintenance window.</param>
/// <param name="HashRateMegabytesPerSecond">Read-rate cap for background hashing; 0 means unlimited.</param>
/// <param name="MaintenanceWindowStartHour">Local hour (0–23) the nightly maintenance window opens.</param>
/// <param name="MaintenanceWindowEndHour">Local hour (0–23) it closes; equal to the start means all day.</param>
/// <param name="NightlyScanEnabled">Whether every enabled library gets a Quick scan once a night in the window.</param>
public sealed record OperationalSettings(int ReviewRetentionDays, int AuditRetentionDays, int ExportRetentionDays,
    int DefaultPageSize, ScanMode DefaultScanMode, long Version, DateTimeOffset UpdatedAt,
    int BackupIntervalHours = 24, int BackupRetentionCount = 7,
    bool HashBacklogEnabled = true, int HashRateMegabytesPerSecond = 40,
    int MaintenanceWindowStartHour = 1, int MaintenanceWindowEndHour = 7, bool NightlyScanEnabled = false)
{
    /// <summary>Whether <paramref name="localTime"/> falls in the maintenance window, which may wrap past midnight.</summary>
    public bool InMaintenanceWindow(DateTime localTime) =>
        MaintenanceWindowStartHour == MaintenanceWindowEndHour ||
        (MaintenanceWindowStartHour < MaintenanceWindowEndHour
            ? localTime.Hour >= MaintenanceWindowStartHour && localTime.Hour < MaintenanceWindowEndHour
            : localTime.Hour >= MaintenanceWindowStartHour || localTime.Hour < MaintenanceWindowEndHour);

    public static OperationalSettings Defaults => new(180, 365, 30, 50, ScanMode.Quick, 1, DateTimeOffset.UtcNow);
}
public sealed record GameDeletionResult(Game Game, IReadOnlyList<GameMedia> Media,
    IReadOnlyList<GameDataRevision> DataRevisions);

public interface ILudariumStore
{
    Task InitializeAsync(CancellationToken cancellationToken);
    Task<int> GetSchemaVersionAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<LibraryRoot>> ListLibrariesAsync(CancellationToken cancellationToken);
    Task<LibraryRoot?> GetLibraryAsync(Guid id, CancellationToken cancellationToken);
    Task<IReadOnlyList<LibraryHealthSummary>> ListLibraryHealthAsync(CancellationToken cancellationToken);
    Task UpsertLibraryAsync(LibraryRoot root, CancellationToken cancellationToken);
    Task<ScanRun> CreateScanAsync(Guid libraryId, ScanMode mode, string? idempotencyKey, CancellationToken cancellationToken);
    Task<IReadOnlyList<ScanRun>> ListScansAsync(CancellationToken cancellationToken);
    /// <summary>The oldest scan the worker should run or resume next, or null when none is runnable.</summary>
    async Task<ScanRun?> GetNextRunnableScanAsync(CancellationToken cancellationToken) =>
        (await ListScansAsync(cancellationToken)).Where(scan => ScanRuns.IsRunnable(scan.State))
            .OrderBy(scan => scan.CreatedAt).FirstOrDefault();
    Task<ScanRun?> GetScanAsync(Guid id, CancellationToken cancellationToken);
    Task UpdateScanAsync(ScanRun scan, CancellationToken cancellationToken);

    /// <summary>
    /// Apply an operator pause, resume or cancel only when the scan's current state allows it
    /// (<see cref="ScanRuns.AllowedSourceStates"/>). Implementations make the check and the write one
    /// atomic step, so a scan that finished meanwhile is never reopened.
    /// </summary>
    async Task<ScanControlResult> ControlScanAsync(Guid scanId, ScanControl control, CancellationToken cancellationToken)
    {
        if (await GetScanAsync(scanId, cancellationToken) is not { } scan) return new(ScanControlOutcome.NotFound, null);
        if (ScanRuns.ApplyControl(scan, control) is not { } updated) return new(ScanControlOutcome.NotAllowed, scan);
        await UpdateScanAsync(updated, cancellationToken);
        return new(ScanControlOutcome.Applied, updated);
    }

    /// <summary>
    /// Persist a running scan's progress and checkpoint while keeping any pause or cancel request
    /// written meanwhile, and return the persisted record so the caller can honour that request.
    /// </summary>
    async Task<ScanRun?> UpdateScanProgressAsync(ScanRun progress, CancellationToken cancellationToken)
    {
        if (await GetScanAsync(progress.Id, cancellationToken) is not { } persisted) return null;
        var merged = ScanProgress.Merge(persisted, progress);
        await UpdateScanAsync(merged, cancellationToken);
        return merged;
    }
    Task UpsertArtifactAsync(Artifact artifact, ContentBlob? content, IReadOnlyList<Evidence> evidence, CancellationToken cancellationToken);
    Task MarkArtifactIgnoredAsync(Guid artifactId, long nextVersion, Evidence evidence, CancellationToken cancellationToken);
    Task<ArtifactOverride?> GetArtifactOverrideAsync(Guid artifactId, CancellationToken cancellationToken);
    Task<Artifact?> FindByPathAsync(Guid libraryId, string relativePath, CancellationToken cancellationToken);
    Task<Artifact?> FindByHashAsync(Guid libraryId, long size, string sha256, CancellationToken cancellationToken);

    /// <summary>
    /// Present artifacts of enabled libraries that have no SHA-256 yet, in id order after
    /// <paramref name="after"/> (<see cref="Guid.Empty"/> for the start).
    /// </summary>
    Task<IReadOnlyList<Artifact>> ListUnhashedArtifactsAsync(Guid after, int limit, CancellationToken cancellationToken);

    /// <summary>The number of artifacts <see cref="ListUnhashedArtifactsAsync"/> would return in total, and their bytes.</summary>
    Task<(long Count, long Bytes)> CountUnhashedArtifactsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Apply the review and audit retention periods (ADR 0081): delete reviews the system resolved
    /// before <paramref name="reviewCutoff"/> together with undo snapshots older than it, and audit
    /// events older than <paramref name="auditCutoff"/> except <see cref="RetentionPolicy.ProtectedAuditActions"/>.
    /// Reviews an operator resolved are decisions and are never deleted.
    /// </summary>
    Task<RetentionResult> ApplyRetentionAsync(DateTimeOffset reviewCutoff, DateTimeOffset auditCutoff, CancellationToken cancellationToken);
    /// <summary>
    /// Mark every present artifact of the library that was not observed as missing, and resolve the
    /// open unknown-content review of each such artifact with <see cref="ReviewIdentity.SystemMissing"/>.
    /// </summary>
    Task<long> MarkMissingExceptAsync(Guid libraryId, IReadOnlySet<string> observedPaths, DateTimeOffset at, CancellationToken cancellationToken);
    Task<Page<Artifact>> SearchArtifactsAsync(string? query, int page, int pageSize, CancellationToken cancellationToken);
    Task<ArtifactDetails?> GetArtifactDetailsAsync(Guid id, CancellationToken cancellationToken);
    Task<DashboardSummary> GetDashboardSummaryAsync(CancellationToken cancellationToken);
    Task<PlayabilitySummary> GetPlayabilitySummaryAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new PlayabilitySummary(0, 0, 0, 0, []));
    Task<StorageSummary> GetStorageSummaryAsync(CancellationToken cancellationToken);
    Task<HealthSummary> GetHealthSummaryAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<Artifact>> GetDuplicatesAsync(CancellationToken cancellationToken);
    Task ReplaceArchiveMembersAsync(Guid artifactId, IReadOnlyList<ArchiveMember> members, CancellationToken cancellationToken);
    Task<IReadOnlyList<ArchiveMember>> ListArchiveMembersAsync(Guid artifactId, CancellationToken cancellationToken);
    Task AddBundleAsync(Bundle bundle, CancellationToken cancellationToken);
    Task<IReadOnlyList<Bundle>> ListBundlesAsync(CancellationToken cancellationToken);
    /// <summary>
    /// Raise a review once. A record with the same id is left alone, except one the system itself
    /// resolved (resolution starting with <see cref="ReviewIdentity.SystemResolutionPrefix"/>), which
    /// is reopened because its condition has returned. Operator decisions are never reopened.
    /// </summary>
    Task AddReviewAsync(ReviewItem item, CancellationToken cancellationToken);

    /// <summary>
    /// Resolve one open, system-raised review whose condition no longer holds, recording
    /// <paramref name="resolution"/> and an audit event attributed to the system. Deferred and
    /// already-resolved reviews are operator territory and are left unchanged.
    /// </summary>
    /// <returns><see langword="true"/> when an open review was resolved.</returns>
    Task<bool> ResolveSystemReviewAsync(Guid reviewId, string resolution, CancellationToken cancellationToken);
    /// <summary>
    /// Resolve the open unknown-content reviews a scan raised for artifacts of the library that have
    /// since been recognised (<see cref="ReviewIdentity.SystemReclassified"/>) or ignored as support
    /// content (<see cref="ReviewIdentity.SystemIgnored"/>), and older duplicate copies of a review the
    /// artifact now has under its deterministic identity (<see cref="ReviewIdentity.SystemSuperseded"/>),
    /// with one audit event per review.
    /// </summary>
    /// <remarks>
    /// Reviews are matched to their artifact through the artifact id in their payload, which reviews
    /// raised before review identities were deterministic also carry. Only open reviews are touched;
    /// deferred and resolved reviews belong to the operator. Work proceeds in bounded batches and is
    /// idempotent.
    /// </remarks>
    /// <returns>The number of reviews resolved.</returns>
    Task<int> ResolveSettledUnknownContentReviewsAsync(Guid libraryId, CancellationToken cancellationToken);
    /// <summary>
    /// Retire the <see cref="HealthRules.UnknownContentCategory"/> findings of the library whose
    /// condition no longer holds: the artifact is recognised, ignored, missing or gone, or the finding
    /// duplicates an older one for the same artifact. Findings are derived health conditions with
    /// deterministic identities and are raised again if the condition returns; each retired batch is
    /// recorded in one audit event that carries the removed findings.
    /// </summary>
    /// <returns>The number of findings retired.</returns>
    Task<int> RetireSettledUnknownContentFindingsAsync(Guid libraryId, CancellationToken cancellationToken);
    Task<IReadOnlyList<ReviewItem>> ListReviewsAsync(CancellationToken cancellationToken);
    Task<Page<ReviewItem>> SearchReviewsAsync(ReviewState? state, string? reason, int page, int pageSize, CancellationToken cancellationToken);
    Task<IReadOnlyList<ReviewGroup>> ListReviewGroupsAsync(ReviewState state, CancellationToken cancellationToken);
    async Task<Page<ReviewGroup>> SearchReviewGroupsAsync(ReviewGroupQuery query,
        CancellationToken cancellationToken)
    {
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);
        IEnumerable<ReviewGroup> groups = await ListReviewGroupsAsync(query.State, cancellationToken);
        if (query.Category?.Equals("actionable", StringComparison.OrdinalIgnoreCase) == true)
            groups = groups.Where(group => group.Category is not ("unknown" or "duplicates"));
        else if (!string.IsNullOrWhiteSpace(query.Category))
            groups = groups.Where(group => group.Category.Equals(query.Category, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var search = query.Search.Trim();
            groups = groups.Where(group => $"{group.Reason} {group.PathPattern} {group.RecommendedAction} {group.Library} {group.Platform}"
                .Contains(search, StringComparison.OrdinalIgnoreCase));
        }
        if (!string.IsNullOrWhiteSpace(query.Library)) groups = groups.Where(group => group.Library == query.Library);
        if (!string.IsNullOrWhiteSpace(query.Platform)) groups = groups.Where(group => group.Platform == query.Platform);
        if (query.Severity is not null) groups = groups.Where(group => group.Severity == query.Severity);
        if (query.Since is not null) groups = groups.Where(group => group.NewestAt >= query.Since);
        groups = query.Order switch
        {
            ReviewGroupOrder.Impact => groups.OrderByDescending(group => group.EstimatedBytes).ThenByDescending(group => group.Count),
            ReviewGroupOrder.Newest => groups.OrderByDescending(group => group.NewestAt),
            _ => groups.OrderByDescending(group => group.Severity).ThenByDescending(group => group.EstimatedBytes).ThenByDescending(group => group.Count)
        };
        var materialized = groups.ToArray();
        return new(materialized.Skip((page - 1) * pageSize).Take(pageSize).ToArray(), page, pageSize, materialized.LongLength);
    }
    Task<ReviewOperation> ResolveReviewGroupAsync(IReadOnlyList<Guid> ids, int expectedCount, string resolution, string actor, CancellationToken cancellationToken);
    Task<ReviewOperation> DeferReviewGroupAsync(IReadOnlyList<Guid> ids, int expectedCount, string reason, string actor, CancellationToken cancellationToken);
    Task<ReviewOperation> ReopenReviewGroupAsync(IReadOnlyList<Guid> ids, int expectedCount, ReviewState sourceState, string reason, string actor, CancellationToken cancellationToken);
    /// <remarks>
    /// <see cref="ReviewBulkAction.AcceptPlatform"/> also sets the media type, so the accepted artifacts
    /// stop being unknown: <paramref name="mediaType"/> when given, otherwise the one type the group's
    /// classification evidence settles under the accepted platform; an ambiguous group is refused with
    /// an <see cref="ArgumentException"/>. Both are kept as an operator override that survives rescans.
    /// <see cref="ReviewBulkAction.ExcludeFolderPattern"/> is refused with a
    /// <see cref="FolderExclusionConflictException"/> when the pattern would hide any present artifact
    /// beyond the previewed ones (see <see cref="PreviewFolderExclusionAsync"/>).
    /// </remarks>
    Task<ReviewOperation> ApplyReviewGroupActionAsync(IReadOnlyList<Guid> ids, int expectedCount, ReviewBulkAction action, string? platform, string? pathPattern, string actor, CancellationToken cancellationToken,
        MediaType? mediaType = null);
    /// <summary>What excluding <paramref name="pathPattern"/> for the reviews <paramref name="ids"/> would hide.</summary>
    Task<FolderExclusionPreview> PreviewFolderExclusionAsync(IReadOnlyList<Guid> ids, string pathPattern, CancellationToken cancellationToken);
    Task UndoReviewOperationAsync(Guid id, string actor, CancellationToken cancellationToken);

    /// <summary>What a bulk decision on exactly these reviews would touch, without changing anything.</summary>
    Task<ReviewGroupPreview> PreviewReviewGroupAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken);

    /// <summary>The most recent bulk review operations, newest first, for the undo history.</summary>
    Task<IReadOnlyList<ReviewOperationSummary>> ListReviewOperationsAsync(int limit, CancellationToken cancellationToken);
    Task<ReviewItem> SetReviewStateAsync(Guid id, ReviewState state, string actor, CancellationToken cancellationToken);
    Task<ManualResolution> ResolveReviewAsync(Guid id, string resolution, string actor, CancellationToken cancellationToken);
    Task UndoResolutionAsync(Guid id, string actor, CancellationToken cancellationToken);
    Task AddClaimAsync(MetadataClaim claim, CancellationToken cancellationToken);
    Task<IReadOnlyList<MetadataClaim>> ListClaimsAsync(string entityType, Guid entityId, CancellationToken cancellationToken);
    Task<Game> CreateGameAsync(string title, string actor, CancellationToken cancellationToken);
    Task<GameDeletionResult> DeleteGameAsync(Guid id, long expectedVersion, string actor,
        CancellationToken cancellationToken);
    Task<Game> UpdateGameAsync(Guid id, string title, long expectedVersion, string actor, CancellationToken cancellationToken);
    Task<Game?> GetGameAsync(Guid id, CancellationToken cancellationToken);
    Task<IReadOnlyList<Game>> ListGamesAsync(CancellationToken cancellationToken);
    Task<Page<Game>> SearchGamesAsync(GameQuery query, CancellationToken cancellationToken);

    /// <summary>Convenience overload for callers that only page through the whole catalog.</summary>
    Task<Page<Game>> SearchGamesAsync(string? query, string? platform, int page, int pageSize,
        CancellationToken cancellationToken) =>
        SearchGamesAsync(new GameQuery { Search = query, Platform = platform, Page = page, PageSize = pageSize },
            cancellationToken);
    Task<Page<WishlistItem>> SearchWishlistAsync(string? query, string? platform, WishlistPriority? priority, WishlistStatus? status, string? sort, int page, int pageSize, CancellationToken cancellationToken);
    Task<WishlistSummary> GetWishlistSummaryAsync(CancellationToken cancellationToken);
    Task<WishlistItem> CreateWishlistItemAsync(WishlistInput input, string actor, CancellationToken cancellationToken);
    Task<WishlistItem> UpdateWishlistItemAsync(Guid id, WishlistInput input, long expectedVersion, string actor, CancellationToken cancellationToken);
    Task DeleteWishlistItemAsync(Guid id, long expectedVersion, string actor, CancellationToken cancellationToken);
    Task<int> ReconcileWishlistAsync(string actor, CancellationToken cancellationToken);
    Task<int> SynchronizeDiscoveredGamesAsync(Guid libraryId, CancellationToken cancellationToken);
    Task<IReadOnlyList<PlatformSummary>> ListPlatformsAsync(CancellationToken cancellationToken);
    Task<Release> CreateReleaseAsync(Guid gameId, string title, string? platform, string? region, string? revision, string actor, CancellationToken cancellationToken);
    Task<Release> UpdateReleaseAsync(Guid id, string title, string? platform, string? region, string? revision, long expectedVersion, string actor, CancellationToken cancellationToken);
    Task DeleteReleaseAsync(Guid id, long expectedVersion, string actor, CancellationToken cancellationToken);
    Task<IReadOnlyList<Release>> ListReleasesAsync(Guid? gameId, CancellationToken cancellationToken);

    /// <summary>Releases for exactly the games named, so a browser page never loads the whole catalog.</summary>
    Task<IReadOnlyList<Release>> ListReleasesForGamesAsync(IReadOnlyList<Guid> gameIds,
        CancellationToken cancellationToken);
    Task<ArtifactDetails?> GetGameArtworkAsync(Guid gameId, CancellationToken cancellationToken);
    Task UpsertGameArtworkAsync(GameArtwork artwork, CancellationToken cancellationToken);
    Task<GameArtwork?> GetSelectedGameArtworkAsync(Guid gameId, CancellationToken cancellationToken,
        string? platform = null);
    Task<IReadOnlyList<GameArtwork>> ListGameArtworkAsync(Guid gameId, CancellationToken cancellationToken);

    /// <summary>
    /// Deselect game-wide (platform-less) covers left from before covers were chosen per platform, for
    /// games that already have a platform cover. Uploaded and manually verified covers stay selected.
    /// Each retired cover is recorded in an <c>ArtworkRetiredBySystem</c> audit event (ADR 0082).
    /// </summary>
    Task<int> RetireLegacyArtworkSelectionsAsync(CancellationToken cancellationToken);
    /// <summary>
    /// Make <paramref name="artworkId"/> the selected cover for its game and platform. When
    /// <paramref name="operatorActor"/> is given the choice is an operator decision: it is recorded as
    /// <see cref="ArtworkVerificationStatus.ManuallyVerified"/> with an audit event, and automatic
    /// enrichment never replaces it.
    /// </summary>
    Task SelectGameArtworkAsync(Guid gameId, Guid artworkId, CancellationToken cancellationToken,
        string? operatorActor = null);

    /// <summary>Selected covers that still need an operator's eye, one per game and platform.</summary>
    Task<IReadOnlyList<GameArtwork>> ListArtworkNeedingReviewAsync(CancellationToken cancellationToken,
        int offset = 0, int limit = 1000);
    Task<IReadOnlyList<ArtworkReviewItem>> ListArtworkReviewItemsAsync(CancellationToken cancellationToken,
        int offset = 0, int limit = 250);
    Task<BackgroundJob> EnqueueJobAsync(string kind, string payloadJson, string? idempotencyKey, CancellationToken cancellationToken);

    /// <summary>
    /// Enqueue an on-demand refresh unless a job of the same kind is already queued or running, in
    /// which case that job is returned. A failed or cancelled earlier run never blocks a new one.
    /// </summary>
    async Task<BackgroundJob> EnqueueJobUnlessActiveAsync(string kind, string payloadJson,
        CancellationToken cancellationToken) =>
        (await ListJobsAsync(cancellationToken)).FirstOrDefault(job =>
            job.Kind == kind && job.State is JobState.Queued or JobState.Leased)
        ?? await EnqueueJobAsync(kind, payloadJson, null, cancellationToken);
    Task<BackgroundJob?> LeaseJobAsync(string worker, TimeSpan lease, CancellationToken cancellationToken);
    Task UpdateJobAsync(BackgroundJob job, CancellationToken cancellationToken);
    Task<IReadOnlyList<BackgroundJob>> ListJobsAsync(CancellationToken cancellationToken);
    Task<BackgroundJob?> GetJobAsync(Guid id, CancellationToken cancellationToken);
    Task RequestJobCancellationAsync(Guid id, CancellationToken cancellationToken);
    Task<BackgroundJob> RetryJobAsync(Guid id, CancellationToken cancellationToken);
    Task UpsertProviderSnapshotAsync(ProviderSnapshot snapshot, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProviderSnapshot>> ListProviderSnapshotsAsync(CancellationToken cancellationToken);
    async Task<SystemMetricsCounts> GetSystemMetricsCountsAsync(CancellationToken cancellationToken)
    {
        var jobs = await ListJobsAsync(cancellationToken);
        var scans = await ListScansAsync(cancellationToken);
        var reviews = await ListReviewGroupsAsync(ReviewState.Open, cancellationToken);
        var artwork = await ListArtworkNeedingReviewAsync(cancellationToken);
        var completedScans = scans.Where(scan => scan.State == ScanState.Completed && scan.StartedAt is not null && scan.FinishedAt is not null).ToArray();
        return new(jobs.Count(job => job.State == JobState.Queued), jobs.Count(job => job.State == JobState.Leased),
            jobs.Count(job => job.State is JobState.Failed or JobState.DeadLetter), jobs.Count,
            scans.Count(scan => scan.State is ScanState.Discovering or ScanState.Processing or ScanState.Verifying),
            scans.Count(scan => scan.State == ScanState.Failed),
            completedScans.Length == 0 ? 0 : Math.Round(completedScans.Average(scan => scan.ItemsCompleted / Math.Max(1, (scan.FinishedAt!.Value - scan.StartedAt!.Value).TotalSeconds)), 2),
            reviews.Count, reviews.Sum(group => group.Count), reviews.Sum(group => group.EstimatedBytes),
            artwork.Count, artwork.Count == 0 ? 100 : Math.Round(artwork.Average(item => item.QualityScore), 2));
    }
    Task<IReadOnlyList<Finding>> ListFindingsAsync(CancellationToken cancellationToken);
    Task AddFindingAsync(Finding finding, CancellationToken cancellationToken);
    Task<IntegritySnapshot> CreateSnapshotAsync(string name, CancellationToken cancellationToken);
    Task<IReadOnlyList<IntegritySnapshot>> ListSnapshotsAsync(CancellationToken cancellationToken);
    Task<IntegritySnapshot?> GetSnapshotAsync(Guid id, CancellationToken cancellationToken);
    Task<OperationalSettings> GetOperationalSettingsAsync(CancellationToken cancellationToken);
    Task<OperationalSettings> SaveOperationalSettingsAsync(OperationalSettings settings, long expectedVersion, CancellationToken cancellationToken);
}

public interface IBrowserPlayStore
{
    Task<BrowserPlayCandidate?> GetBrowserPlayCandidateAsync(Guid gameId, CancellationToken cancellationToken);
    Task<IReadOnlyList<NativeLaunchCandidate>> ListSwitchLaunchCandidatesAsync(Guid gameId, CancellationToken cancellationToken) =>
        ListSwitchLaunchCandidatesAsync(gameId, "switch", cancellationToken);
    /// <summary>The linked containers of a Switch-family game: platform <c>switch</c> or <c>switch2</c> (ADR 0099).</summary>
    Task<IReadOnlyList<NativeLaunchCandidate>> ListSwitchLaunchCandidatesAsync(Guid gameId, string platform, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<NativeLaunchCandidate>>([]);
    Task<IReadOnlyList<NativeLaunchCandidate>> ListDolphinLaunchCandidatesAsync(Guid gameId, string platform,
        CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<NativeLaunchCandidate>>([]);
    Task<int> CountActiveBrowserPlaySessionsAsync(DateTimeOffset now, CancellationToken cancellationToken);
    Task SaveBrowserPlaySessionAsync(BrowserPlaySession session, string actor, CancellationToken cancellationToken);
    Task<BrowserPlaySession?> GetBrowserPlaySessionAsync(Guid sessionId, CancellationToken cancellationToken);
    Task EndBrowserPlaySessionAsync(Guid sessionId, PlaySessionState state, string actor,
        string? errorCode, string? errorMessage, CancellationToken cancellationToken);
}

public interface IFirmwareStore
{
    Task<IReadOnlyList<FirmwareAsset>> ListFirmwareAssetsAsync(CancellationToken cancellationToken);
    Task<FirmwareAsset?> GetFirmwareAssetAsync(Guid id, CancellationToken cancellationToken);
    Task<FirmwareAsset?> GetSelectedFirmwareAssetAsync(string platform, string slot, CancellationToken cancellationToken);
    Task SaveFirmwareAssetAsync(FirmwareAsset asset, string actor, CancellationToken cancellationToken);
    Task<IReadOnlyList<FirmwareAsset>> DeleteFirmwareAssetAsync(Guid id, long expectedVersion, string actor,
        CancellationToken cancellationToken);
}

public interface IBrowserPlayService
{
    Task<BrowserPlayCapability> GetCapabilityAsync(Guid gameId, CancellationToken cancellationToken);
    Task<BrowserPlayLaunch> StartAsync(Guid gameId, string actor, CancellationToken cancellationToken);
    Task<BrowserPlaySession?> GetSessionAsync(Guid sessionId, CancellationToken cancellationToken);
    Task<BrowserPlaySession?> AuthorizeAsync(Guid sessionId, string token, CancellationToken cancellationToken);
    Task<AuthorizedBrowserPlaySource?> AuthorizeSourceAsync(Guid sessionId, string token, CancellationToken cancellationToken);
    Task<BrowserPlayContent?> OpenContentAsync(Guid sessionId, string token, CancellationToken cancellationToken);
    Task<FirmwareContent?> OpenFirmwareAsync(Guid sessionId, string token, CancellationToken cancellationToken);
    Task CancelAsync(Guid sessionId, string actor, CancellationToken cancellationToken);
}

public interface IGameDiscoveryService
{
    bool Configured { get; }
    Task<GameDiscoveryResponse> SearchAsync(string query, CancellationToken cancellationToken);
}

public interface ILibraryExperienceStore
{
    Task<IReadOnlyList<GameGroup>> ListCollectionsAsync(CancellationToken cancellationToken);
    Task<GameGroup?> GetCollectionAsync(Guid id, CancellationToken cancellationToken);
    Task<GameGroup> CreateCollectionAsync(GameCollectionInput input, string actor, CancellationToken cancellationToken);
    Task<GameGroup> UpdateCollectionAsync(Guid id, GameCollectionInput input, long expectedVersion, string actor, CancellationToken cancellationToken);
    Task DeleteCollectionAsync(Guid id, long expectedVersion, string actor, CancellationToken cancellationToken);
    Task AddCollectionGameAsync(Guid collectionId, Guid gameId, string actor, CancellationToken cancellationToken);
    Task RemoveCollectionGameAsync(Guid collectionId, Guid gameId, string actor, CancellationToken cancellationToken);
    Task<Page<Game>> SearchCollectionGamesAsync(Guid collectionId, int page, int pageSize, CancellationToken cancellationToken);
    Task<IReadOnlyList<TagSummary>> ListTagsAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<GameTag>> ListGameTagsAsync(Guid gameId, CancellationToken cancellationToken);
    Task<GameTag> AddGameTagAsync(Guid gameId, string name, string actor, CancellationToken cancellationToken);
    Task DeleteGameTagAsync(Guid gameId, Guid tagId, string actor, CancellationToken cancellationToken);
    Task<GameUserState> GetGameUserStateAsync(Guid gameId, CancellationToken cancellationToken);
    Task<GameUserState> SaveGameUserStateAsync(Guid gameId, GameUserStateInput input, long expectedVersion, string actor, CancellationToken cancellationToken);
    Task<GameUserState> RecordGamePlayedAsync(Guid gameId, string actor, CancellationToken cancellationToken);
    Task<IReadOnlyList<RecentlyPlayedGame>> ListRecentlyPlayedGamesAsync(int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<GameRelation>> ListGameRelationsAsync(Guid gameId, CancellationToken cancellationToken);
    Task<GameRelation> AddGameRelationAsync(Guid gameId, GameRelationInput input, string actor, CancellationToken cancellationToken);
    Task DeleteGameRelationAsync(Guid gameId, Guid relationId, string actor, CancellationToken cancellationToken);
    Task<IReadOnlyList<GameMedia>> ListGameMediaAsync(Guid gameId, CancellationToken cancellationToken);
    Task<GameMedia> AddExternalGameMediaAsync(Guid gameId, GameMediaInput input, string actor, CancellationToken cancellationToken);
    Task UpsertGameMediaAsync(GameMedia media, CancellationToken cancellationToken);
    Task<GameMedia?> GetGameMediaAsync(Guid mediaId, CancellationToken cancellationToken);
    Task DeleteGameMediaAsync(Guid gameId, Guid mediaId, string actor, CancellationToken cancellationToken);
    Task<GameAchievementProgress?> GetAchievementProgressAsync(Guid gameId, CancellationToken cancellationToken);
    Task UpsertAchievementProgressAsync(GameAchievementProgress progress, CancellationToken cancellationToken);
    Task<IReadOnlyList<PlatformDefinition>> ListPlatformDefinitionsAsync(CancellationToken cancellationToken);
    Task<PlatformDefinition> CreatePlatformDefinitionAsync(PlatformDefinitionInput input, string actor, CancellationToken cancellationToken);
    Task<PlatformDefinition> UpdatePlatformDefinitionAsync(string id, PlatformDefinitionInput input, long expectedVersion, string actor, CancellationToken cancellationToken);
}

public interface IGameDataVaultStore
{
    Task<IReadOnlyList<GameDataItem>> ListGameDataAsync(Guid gameId, CancellationToken cancellationToken);
    Task<GameDataItem?> GetGameDataAsync(Guid entryId, CancellationToken cancellationToken);
    Task<Page<GameDataRevision>> ListGameDataRevisionsAsync(Guid entryId, int page, int pageSize,
        CancellationToken cancellationToken);
    Task<GameDataRevision?> GetGameDataRevisionAsync(Guid revisionId, CancellationToken cancellationToken);
    Task<GameDataItem> SaveGameDataRevisionAsync(Guid gameId, Guid entryId, GameDataEntryInput input,
        long expectedVersion, GameDataRevision revision, string actor, CancellationToken cancellationToken);
    Task<GameDataItem> UpdateGameDataAsync(Guid gameId, Guid entryId, GameDataMetadataInput input,
        long expectedVersion, string actor, CancellationToken cancellationToken);
    Task<IReadOnlyList<GameDataRevision>> DeleteGameDataAsync(Guid gameId, Guid entryId,
        long expectedVersion, string actor, CancellationToken cancellationToken);
    Task<GameDataSummary> GetGameDataSummaryAsync(Guid? gameId, CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> ListGameDataRevisionLocationsAsync(CancellationToken cancellationToken);
}

public interface IGameMetadataProvider
{
    ProviderDescriptor Describe();
    Task<ProviderGameResult?> EnrichAsync(Game game, Release? release, CancellationToken cancellationToken);
}

public interface IGameProviderHub
{
    IReadOnlyList<ProviderDescriptor> DescribeProviders();
    Task<ProviderValidationResult> ValidateAsync(string providerId, CancellationToken cancellationToken);
    Task<ProviderHubResult> EnrichAsync(IReadOnlyList<Game> games, IReadOnlyList<Release> releases,
        CancellationToken cancellationToken, Func<int, int, Task>? progress = null);
}

public interface ICatalogStore
{
    Task UpsertCatalogSourceAsync(CatalogSource source, CancellationToken cancellationToken);
    Task UpsertCatalogEntriesAsync(IReadOnlyList<CatalogEntry> entries, CancellationToken cancellationToken);
    Task<IReadOnlyList<CatalogSource>> ListCatalogSourcesAsync(CancellationToken cancellationToken);
    Task<int> MatchCatalogAsync(Guid sourceId, CancellationToken cancellationToken);
    Task<IReadOnlyList<MatchCandidate>> ListMatchCandidatesAsync(CancellationToken cancellationToken);
}

public interface IReadOnlyLibraryFileSystem
{
    RootVerification Verify(string path);
    IAsyncEnumerable<FileObservation> EnumerateAsync(LibraryRoot root, CancellationToken cancellationToken);
    ValueTask<Stream> OpenReadAsync(LibraryRoot root, string relativePath, CancellationToken cancellationToken);
    string ResolveContainedPath(LibraryRoot root, string relativePath);
}

public sealed record FileObservation(string RelativePath, long Size, DateTimeOffset ModifiedAt);

public interface IScanCoordinator
{
    Task<ScanRun> RequestAsync(Guid libraryId, ScanMode mode, string? idempotencyKey, CancellationToken cancellationToken);
    Task ExecuteAsync(Guid scanId, CancellationToken cancellationToken);
    Task CancelAsync(Guid scanId, CancellationToken cancellationToken);
}

public interface ICatalogImporter
{
    Task<CatalogSource> ImportLogiqxAsync(string name, string version, Stream input, CancellationToken cancellationToken);
}

public interface ISnapshotComparer
{
    IReadOnlyList<SnapshotChange> Compare(IntegritySnapshot before, IntegritySnapshot after);
}

public sealed record SupportBundleResult(string FileName, DateTimeOffset CreatedAt, int LibraryCount, int ScanCount);
public interface ISupportBundleService
{
    Task<SupportBundleResult> CreateAsync(CancellationToken cancellationToken);
}

public sealed record InventoryExportResult(string FileName, string Format, long Count, DateTimeOffset CreatedAt);
public interface IInventoryExportService
{
    Task<InventoryExportResult> CreateAsync(string format, CancellationToken cancellationToken);
}

public sealed record GameCatalogExportResult(string FileName, string Format, long Count, DateTimeOffset CreatedAt);
public sealed record GameCatalogExportFile(Stream Content, string ContentType, long Length, string FileName);
public interface IGameCatalogExportService
{
    Task<GameCatalogExportResult> CreateAsync(string format, CancellationToken cancellationToken);
    Task<GameCatalogExportFile?> OpenAsync(string fileName, CancellationToken cancellationToken);
}
