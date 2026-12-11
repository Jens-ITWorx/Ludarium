namespace Ludarium.Domain;

public enum LibraryKind { Rom, WindowsPackage, DiscImage, Mixed, Unsorted }
public enum HashPolicy { Sha256, CatalogCompatible, OnDemand }
public enum ScanMode { Quick, Deep, Integrity }
public enum ScanState { Queued, Verifying, Discovering, Processing, Paused, Cancelling, Completed, Failed, Cancelled }
public enum ArtifactState { Present, Missing, LibraryUnavailable, Ignored, Superseded }
public enum MediaType { Rom, DiscDescriptor, DiscImage, Archive, WindowsPackage, Document, SupportFile, Unknown }
public enum Confidence { None, Low, Medium, High, Deterministic }
public enum BundleKind { SingleRom, CueBin, MultiDisc, WindowsInstaller, ArchiveGroup, ExtractedTitle }
public enum BundleState { Complete, CompleteWithWarnings, Incomplete, Ambiguous, Unverified }
public enum ReviewState { Open, Deferred, Resolved }
public enum ReviewBulkAction { ClassifySupportContent, AcceptPlatform, ExcludeFolderPattern }
public enum Severity { Info, Notice, Warning, Critical }
public enum JobState { Queued, Leased, Paused, Completed, Failed, DeadLetter, Cancelled }
public enum ArtworkRole { VerifiedBoxFront, BoxFront, Poster, Banner, Screenshot, GeneratedFallback, UserUpload }
public enum ArtworkVerificationStatus { Unverified, AutomaticallyVerified, ManuallyVerified, NeedsReview, Rejected }
public enum WishlistPriority { Low, Normal, High }
public enum WishlistStatus { Interested, WaitingForRelease, WaitingForSale, Reserved, Acquired }
public enum CollectionKind { Static, Smart, Virtual }
public enum GamePlayStatus { None, Backlog, Playing, Paused, Completed, Abandoned }
public enum GameRelationKind { Dlc, Mod, Hack, Patch, Translation, Expansion, Manual, Extra, Sequel, Prequel }
public enum GameMediaKind { Screenshot, Manual, Background, Logo, Video, Soundtrack }
public enum GameDataKind { Save, SaveState }
public enum ReleaseOrigin { Scan, Manual }
public enum GameOrigin { Scan, Manual }
public enum BrowserPlayState { Available, Disabled, UnsupportedPlatform, UnsupportedFormat, MissingRom, MissingCore, EmulatorUnavailable, AmbiguousMapping, CapacityReached, Expired, Cancelled, Failed }
public enum PlaySessionState { Starting, Ready, Active, Completed, Cancelled, Expired, Failed }
public enum FirmwareAssetKind { Bios, Firmware, KeySet }

public sealed record LibraryRoot(
    Guid Id, string Name, string Path, LibraryKind Kind, bool Recursive, HashPolicy HashPolicy,
    bool InspectArchives, int MaxConcurrency, bool Enabled, bool ReadOnlyRequired,
    bool? IsReadOnly = null, bool IsAvailable = false, DateTimeOffset? LastVerifiedAt = null,
    string[]? Exclusions = null, long Version = 1, bool? HasEntries = null)
{
    public static LibraryRoot Create(string name, string path, LibraryKind kind, bool recursive = true,
        HashPolicy hashPolicy = HashPolicy.Sha256, bool inspectArchives = true, int maxConcurrency = 1)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Library name is required.", nameof(name));
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path))
            throw new ArgumentException("Library path must be absolute.", nameof(path));
        return new(Guid.NewGuid(), name.Trim(), System.IO.Path.GetFullPath(path), kind, recursive, hashPolicy,
            inspectArchives, Math.Clamp(maxConcurrency, 1, 8), true, true);
    }
}

public sealed record LibraryHealthSummary(Guid LibraryId, long Artifacts, long Games, long Bytes,
    IReadOnlyList<string> DetectedPlatforms, DateTimeOffset? LastFullScan, DateTimeOffset? LastIncrementalScan,
    long HashedArtifacts, long UnhashedBytes, DateTimeOffset? LastIntegrityScan);

public sealed record Artifact(
    Guid Id, Guid LibraryId, string RelativePath, long Size, DateTimeOffset ModifiedAt,
    ArtifactState State, MediaType MediaType, Confidence Confidence, Guid? ContentBlobId,
    DateTimeOffset FirstSeenAt, DateTimeOffset LastSeenAt, string? Signature,
    string? Platform, long Version = 1, string? Sha256 = null);

public sealed record ArtifactOverride(Guid ArtifactId, MediaType? MediaType, string? Platform, bool Ignore,
    string Actor, DateTimeOffset CreatedAt);

public sealed record ContentBlob(Guid Id, long Size, string Sha256, string? Sha1, string? Crc32,
    DateTimeOffset VerifiedAt);

public sealed record ArchiveMember(Guid Id, Guid ParentArtifactId, int Sequence, string Path, long CompressedSize,
    long UncompressedSize, bool IsDirectory, bool UnsafePath, Guid? ContentBlobId);

public sealed record Evidence(string Kind, string Value, string Source, string SourceVersion,
    Confidence Confidence, DateTimeOffset ObservedAt);

public sealed record MetadataClaim(Guid Id, string EntityType, Guid EntityId, string Field, string Value,
    string SourceType, string SourceId, Confidence Confidence, IReadOnlyList<Evidence> Evidence,
    bool ManualLock, DateTimeOffset CreatedAt, Guid? SupersedesId = null);

public sealed record BundleMember(Guid ArtifactId, string Role, int Sequence, bool Required, string Evidence);

public sealed record Bundle(Guid Id, BundleKind Kind, string Name, BundleState State,
    IReadOnlyList<BundleMember> Members, IReadOnlyList<string> Findings, long Version = 1);

public sealed record ReviewItem(Guid Id, string Reason, Severity Severity, ReviewState State,
    string PayloadJson, DateTimeOffset CreatedAt, DateTimeOffset? ResolvedAt = null,
    string? Resolution = null);

public sealed record ReviewGroup(string Key, string Category, string Reason, Severity Severity,
    long Count, long EstimatedBytes, string? Library, string? Platform, string PathPattern,
    DateTimeOffset OldestAt, DateTimeOffset NewestAt, string RecommendedAction,
    IReadOnlyList<Guid> ReviewIds, string? Resolution = null, DateTimeOffset? ResolvedAt = null,
    long? TotalCount = null);

public sealed record ReviewOperation(Guid Id, IReadOnlyList<ReviewItem> Before,
    string Resolution, string Actor, DateTimeOffset CreatedAt, DateTimeOffset? UndoneAt = null,
    IReadOnlyList<Artifact>? BeforeArtifacts = null, ReviewBulkAction? BulkAction = null,
    IReadOnlyList<LibraryRoot>? BeforeLibraries = null, string? ScopePattern = null,
    IReadOnlyList<ArtifactOverride>? BeforeOverrides = null,
    IReadOnlyList<ReviewItem>? After = null, IReadOnlyList<Artifact>? AfterArtifacts = null,
    IReadOnlyList<LibraryRoot>? AfterLibraries = null, IReadOnlyList<ArtifactOverride>? AfterOverrides = null,
    IReadOnlyList<long>? AddedEvidenceIds = null);

public sealed record Finding(Guid Id, string Category, Severity Severity, string Message,
    Guid? ArtifactId, Guid? BundleId, DateTimeOffset CreatedAt);

public sealed record Game(Guid Id, string Title, DateTimeOffset CreatedAt, long Version = 1,
    GameOrigin Origin = GameOrigin.Scan);
public sealed record WishlistItem(Guid Id, Guid? GameId, string Title, string? Platform,
    WishlistPriority Priority, string? Notes, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    long Version = 1, WishlistStatus Status = WishlistStatus.Interested, decimal? DesiredPrice = null,
    decimal? CurrentPrice = null, string? Currency = null, string? StoreName = null, string? StoreUrl = null,
    string? Edition = null, string? Region = null, DateTimeOffset? ReleaseDate = null,
    string? ExternalProvider = null, string? ExternalId = null, string? ArtworkUrl = null);
public sealed record WishlistInput(Guid? GameId, string Title, string? Platform, WishlistPriority Priority,
    string? Notes, WishlistStatus Status = WishlistStatus.Interested, decimal? DesiredPrice = null,
    decimal? CurrentPrice = null, string? Currency = null, string? StoreName = null, string? StoreUrl = null,
    string? Edition = null, string? Region = null, DateTimeOffset? ReleaseDate = null,
    string? ExternalProvider = null, string? ExternalId = null, string? ArtworkUrl = null);
public sealed record GameArtwork(Guid Id, Guid GameId, ArtworkRole Role, ArtworkVerificationStatus VerificationStatus,
    string Source, string? Provider, string? ExternalId, string MatchMethod, Confidence Confidence,
    int? Width, int? Height, decimal? AspectRatio, long Length, string Sha256, decimal QualityScore,
    DateTimeOffset RetrievedAt, bool Selected = true, string? Platform = null);
public sealed record ArtworkReviewItem(Guid GameId, string Title, GameArtwork Artwork);
public sealed record BackgroundJob(Guid Id, string Kind, JobState State, string PayloadJson,
    long ItemsCompleted, long? ItemsTotal, int Attempts, int MaxAttempts, DateTimeOffset ScheduledAt,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string? LeaseOwner = null,
    DateTimeOffset? LeaseUntil = null, bool CancellationRequested = false, string? Error = null);
public sealed record ProviderSnapshot(Guid Id, string Provider, string Version, string State, string? ETag,
    string Sha256, DateTimeOffset RetrievedAt, DateTimeOffset ExpiresAt, DateTimeOffset? LastSuccessfulSyncAt,
    string? Error = null);
public sealed record Release(Guid Id, Guid GameId, string Title, string? Platform, string? Region,
    string? Revision, DateTimeOffset CreatedAt, long Version = 1, ReleaseOrigin Origin = ReleaseOrigin.Scan);
public sealed record CollectionRule(string? Query = null, string? Platform = null, string[]? Tags = null,
    GamePlayStatus? Status = null, bool? Favorite = null, string? MetadataField = null,
    string? MetadataValue = null);
public sealed record GameGroup(Guid Id, string Name, string? Description, CollectionKind Kind,
    CollectionRule? Rule, bool Pinned, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    long Version = 1, long GameCount = 0);
public sealed record GameTag(Guid Id, Guid GameId, string Name, string NormalizedName, string SourceType,
    string SourceId, Confidence Confidence, bool ManualLock, DateTimeOffset CreatedAt);
public sealed record TagSummary(string Name, string NormalizedName, long GameCount);
public sealed record GameUserState(Guid GameId, bool Favorite, GamePlayStatus Status, int? Rating,
    int? Difficulty, decimal? CompletionPercent, string? Notes, int PlayCount,
    DateTimeOffset? LastPlayedAt, DateTimeOffset UpdatedAt, long Version = 1)
{
    public static GameUserState Empty(Guid gameId) => new(gameId, false, GamePlayStatus.None, null,
        null, null, null, 0, null, DateTimeOffset.UtcNow, 0);
}
public sealed record RecentlyPlayedGame(Game Game, GameUserState State);
public sealed record GameRelation(Guid Id, Guid GameId, GameRelationKind Kind, string Title,
    Guid? RelatedGameId, Guid? ArtifactId, string SourceType, string SourceId, Confidence Confidence,
    bool ManualLock, DateTimeOffset CreatedAt);
public sealed record GameMedia(Guid Id, Guid GameId, GameMediaKind Kind, string Title, string Source,
    string? Provider, string? ExternalId, string? Location, string? ContentType, long? Length,
    string? Sha256, bool AppOwned, bool Selected, DateTimeOffset CreatedAt);
public sealed record Achievement(Guid Id, string ExternalId, string Title, string? Description,
    int Points, bool Unlocked, DateTimeOffset? UnlockedAt, string? BadgeUrl);
public sealed record GameAchievementProgress(Guid GameId, string Provider, string ExternalGameId,
    int Earned, int Total, DateTimeOffset UpdatedAt, IReadOnlyList<Achievement> Achievements);
public sealed record PlatformDefinition(string Id, string Name, string Category, string[] Aliases,
    bool MetadataOnly, bool Custom, bool Enabled, DateTimeOffset UpdatedAt, long Version = 1);
public sealed record GameDataEntry(Guid Id, Guid GameId, GameDataKind Kind, string Name,
    string? Emulator, string? Device, string? Notes, Guid CurrentRevisionId, int RevisionCount,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, long Version = 1);
public sealed record GameDataRevision(Guid Id, Guid EntryId, int Sequence, string FileName,
    string ContentType, long Length, string Sha256, string Location, string SourceType,
    string SourceId, DateTimeOffset CreatedAt);
public sealed record GameDataItem(GameDataEntry Entry, GameDataRevision CurrentRevision);
public sealed record GameDataSummary(long Saves, long SaveStates, long Revisions, long Bytes);
public sealed record BrowserPlayCandidate(Guid GameId, Guid ArtifactId, string GameTitle, string Platform,
    string RelativePath, long Size, string? Sha256, bool SourceReadOnly, string? SetIdentity = null);
public sealed record BrowserPlayCapability(Guid GameId, bool Available, BrowserPlayState State,
    string Message, string? Platform = null, string? Emulator = null, string? Core = null,
    bool DesktopRecommended = false, DateTimeOffset? CheckedAt = null, bool AutomaticRestore = false);
public sealed record BrowserPlaySession(Guid Id, Guid GameId, Guid ArtifactId, PlaySessionState State,
    string Platform, string Emulator, string Core, string LaunchUrl, string TokenHash,
    DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? EndedAt = null,
    string? ErrorCode = null, string? ErrorMessage = null);
public sealed record FirmwareAsset(Guid Id, string Platform, string Slot, FirmwareAssetKind Kind,
    string FileName, long Length, string Sha256, string Location, bool Selected,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, long Version = 1);
public sealed record CatalogSource(Guid Id, string Name, string Format, string Version, string? Sha256,
    string State, DateTimeOffset ImportedAt, int EntryCount);
public sealed record CatalogEntry(Guid Id, Guid SourceId, string GameName, string RomName, long? Size,
    string? Sha256, string? Sha1, string? Crc32, string Identity);
public sealed record MatchScoreComponent(string Kind, decimal Weight, string Evidence);
public sealed record MatchCandidate(Guid Id, Guid ArtifactId, Guid CatalogEntryId, decimal Score,
    IReadOnlyList<MatchScoreComponent> Components, string State, DateTimeOffset CreatedAt);

public sealed record ScanRun(Guid Id, Guid LibraryId, ScanMode Mode, ScanState State, string Stage,
    long ItemsCompleted, long? ItemsTotal, long BytesCompleted, long? BytesTotal,
    string? Checkpoint, bool CancellationRequested, DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt = null, DateTimeOffset? FinishedAt = null, string? Error = null,
    long NewItems = 0, long ChangedItems = 0, long MovedItems = 0, long DeletedItems = 0)
{
    public ScanRun Transition(ScanState next, string stage)
    {
        var allowed = State switch
        {
            ScanState.Queued => next is ScanState.Verifying or ScanState.Cancelled,
            ScanState.Verifying => next is ScanState.Discovering or ScanState.Failed or ScanState.Cancelling,
            ScanState.Discovering => next is ScanState.Processing or ScanState.Paused or ScanState.Cancelling or ScanState.Failed,
            ScanState.Processing => next is ScanState.Completed or ScanState.Paused or ScanState.Cancelling or ScanState.Failed,
            ScanState.Paused => next is ScanState.Discovering or ScanState.Processing or ScanState.Cancelling,
            ScanState.Cancelling => next is ScanState.Cancelled,
            _ => false
        };
        if (!allowed) throw new InvalidOperationException($"Invalid scan transition {State} -> {next}.");
        var now = DateTimeOffset.UtcNow;
        return this with
        {
            State = next,
            Stage = stage,
            StartedAt = StartedAt ?? now,
            FinishedAt = next is ScanState.Completed or ScanState.Failed or ScanState.Cancelled ? now : null
        };
    }
}

public sealed record IntegritySnapshot(Guid Id, string Name, string SchemaVersion, string ApplicationVersion,
    DateTimeOffset CreatedAt, IReadOnlyList<SnapshotItem> Items);

public sealed record SnapshotItem(Guid LibraryId, string RelativePath, long Size, string Sha256,
    Guid ArtifactId, Guid? BundleId);

public enum SnapshotChangeKind { Added, Removed, Moved, ContentChanged, Unchanged }
public sealed record SnapshotChange(SnapshotChangeKind Kind, SnapshotItem? Before, SnapshotItem? After, string Explanation);

public sealed record AuditEvent(Guid Id, string Actor, string Action, string TargetType, Guid TargetId,
    string? BeforeJson, string? AfterJson, Guid CorrelationId, DateTimeOffset CreatedAt);

public sealed record ManualResolution(Guid Id, Guid ReviewItemId, string Action, string Actor,
    string BeforeJson, string AfterJson, DateTimeOffset CreatedAt, DateTimeOffset? UndoneAt = null);
