export type Status = {
  version: string;
  schemaVersion: number;
  libraries: number;
  artifacts: number;
  presentArtifacts: number;
  games: number;
  releases: number;
  bundles: number;
  totalBytes: number;
  hashedArtifacts: number;
  recognizedArtifacts: number;
  unknownArtifacts: number;
  missingArtifacts: number;
  duplicateArtifacts: number;
  duplicateBytes: number;
  openReviews: number;
  openReviewRecords: number;
  artworkNeedingReview: number;
  criticalFindings: number;
  activeScans: number;
  rootsRequiringAttention: number;
  excludedSupportGames: number;
  unresolvedGameCandidates: number;
  lastFullScanAt: string | null;
  lastIncrementalScanAt: string | null;
  catalogImportedWithoutScan: boolean;
  confidencePercent: number | null;
};
export type Library = {
  id: string;
  name: string;
  path: string;
  kind: string;
  isAvailable: boolean;
  isReadOnly: boolean | null;
  enabled: boolean;
  hashPolicy: string;
  inspectArchives: boolean;
  maxConcurrency: number;
  recursive: boolean;
  hasEntries: boolean | null;
  version: number;
  lastVerifiedAt: string | null;
};
export type LibraryHealth = {
  libraryId: string;
  artifacts: number;
  games: number;
  bytes: number;
  detectedPlatforms: string[];
  lastFullScan: string | null;
  lastIncrementalScan: string | null;
  hashedArtifacts: number;
  unhashedBytes: number;
  lastIntegrityScan: string | null;
};
export type Artifact = {
  id: string;
  libraryId?: string;
  lastSeenAt?: string;
  relativePath: string;
  size: number;
  mediaType: string;
  platform: string | null;
  confidence: string;
  state: string;
  sha256: string | null;
  modifiedAt: string;
};
export type Finding = {
  id: string;
  category: string;
  severity: string;
  message: string;
  artifactId: string | null;
  bundleId: string | null;
  createdAt: string;
};
export type Bundle = {
  id: string;
  name: string;
  kind: string;
  state: string;
  members: { artifactId: string; role: string; sequence: number; required?: boolean; evidence?: string }[];
  findings: string[];
};
export type ArtifactDetails = {
  artifact: Artifact;
  contentBlob?: { id: string; size: number; sha256: string; sha1: string | null; crc32: string | null; verifiedAt: string } | null;
  library: Library;
  evidence: {
    kind: string;
    value: string;
    source: string;
    confidence: string;
    observedAt: string;
  }[];
  archiveMembers: {
    id: string;
    path: string;
    sequence?: number;
    isDirectory?: boolean;
    compressedSize?: number;
    uncompressedSize: number;
    unsafePath: boolean;
  }[];
  bundles: Bundle[];
  findings: Finding[];
  duplicates: Artifact[];
};
export type Game = {
  id: string;
  title: string;
  createdAt: string;
  version: number;
  origin: "Scan" | "Manual";
};
export type CollectionRule = {
  query?: string | null;
  platform?: string | null;
  tags?: string[] | null;
  status?: GamePlayStatus | null;
  favorite?: boolean | null;
  metadataField?: string | null;
  metadataValue?: string | null;
};
export type GameGroup = {
  id: string;
  name: string;
  description: string | null;
  kind: "Static" | "Smart" | "Virtual";
  rule: CollectionRule | null;
  pinned: boolean;
  createdAt: string;
  updatedAt: string;
  version: number;
  gameCount: number;
};
export type GamePlayStatus = "None" | "Backlog" | "Playing" | "Paused" | "Completed" | "Abandoned";
export type GameUserState = {
  gameId: string;
  favorite: boolean;
  status: GamePlayStatus;
  rating: number | null;
  difficulty: number | null;
  completionPercent: number | null;
  notes: string | null;
  playCount: number;
  lastPlayedAt: string | null;
  updatedAt: string;
  version: number;
};
export type RecentlyPlayedGame = { game: Game; state: GameUserState };
export type GameTag = { id: string; gameId: string; name: string; normalizedName: string; sourceType: string; sourceId: string; createdAt: string };
export type TagSummary = { name: string; normalizedName: string; gameCount: number };
export type GameRelation = {
  id: string; gameId: string; kind: "Dlc" | "Mod" | "Hack" | "Patch" | "Translation" | "Expansion" | "Manual" | "Extra" | "Sequel" | "Prequel";
  title: string; relatedGameId: string | null; artifactId: string | null; sourceType: string; sourceId: string;
  confidence: string; manualLock: boolean; createdAt: string;
};
export type GameMedia = {
  id: string; gameId: string; kind: "Screenshot" | "Manual" | "Background" | "Logo" | "Video" | "Soundtrack";
  title: string; source: string; provider: string | null; externalId: string | null; location: string | null;
  contentType: string | null; length: number | null; sha256: string | null; appOwned: boolean; selected: boolean; createdAt: string;
};
export type GameDataKind = "Save" | "SaveState";
export type GameDataEntry = {
  id: string; gameId: string; kind: GameDataKind; name: string; emulator: string | null;
  device: string | null; notes: string | null; currentRevisionId: string; revisionCount: number;
  createdAt: string; updatedAt: string; version: number;
};
export type GameDataRevision = {
  id: string; entryId: string; sequence: number; fileName: string; contentType: string;
  length: number; sha256: string; location: string; sourceType: string; sourceId: string; createdAt: string;
};
export type GameDataItem = { entry: GameDataEntry; currentRevision: GameDataRevision };
export type GameDataSummary = { saves: number; saveStates: number; revisions: number; bytes: number };
export type Achievement = { id: string; externalId: string; title: string; description: string | null; points: number; unlocked: boolean; unlockedAt: string | null; badgeUrl: string | null };
export type GameAchievementProgress = { gameId: string; provider: string; externalGameId: string; earned: number; total: number; updatedAt: string; achievements: Achievement[] };
export type PlatformDefinition = { id: string; name: string; category: string; aliases: string[]; metadataOnly: boolean; custom: boolean; enabled: boolean; updatedAt: string; version: number };
export type ProviderDescriptor = { id: string; name: string; configured: boolean; state: string; capabilities: string[]; requiresInternet: boolean; attributionUrl: string; message: string | null; lastSuccessfulSyncAt: string | null };
export type ProviderValidationResult = { providerId: string; provider: string; state: string; configured: boolean; reachable: boolean; fixtureMatched: boolean; message: string; checkedAt: string };
export type BrowserPlayCapability = {
  gameId: string; available: boolean; state: "Available" | "Disabled" | "UnsupportedPlatform" | "UnsupportedFormat" | "MissingRom" | "MissingCore" | "EmulatorUnavailable" | "AmbiguousMapping" | "CapacityReached" | "Expired" | "Cancelled" | "Failed";
  message: string; platform: string | null; emulator: string | null; core: string | null; desktopRecommended: boolean; checkedAt: string | null; automaticRestore: boolean;
};
export type BrowserPlaySession = {
  id: string; gameId: string; state: "Starting" | "Ready" | "Active" | "Completed" | "Cancelled" | "Expired" | "Failed";
  platform: string; emulator: string; core: string; launchUrl: string; createdAt: string; expiresAt: string; endedAt: string | null; errorCode: string | null; errorMessage: string | null;
};
/** One isolated native remote player, exactly as /system/remote-players describes it. */
export type RemotePlayerStatus = {
  key: string; configured: boolean; reachable: boolean; running: boolean; url: string | null;
  emulator: string; platforms: string[]; sourceLibraryReadOnly: boolean; exactGameLaunch: boolean;
  embeddedAvailable: boolean; supportsSavestates: boolean; automaticRestore: boolean; saveMode: string;
  prodKeysConfigured: boolean | null; titleKeysConfigured: boolean | null; message: string;
};
/** Keyed by player, so a new sidecar appears without a frontend change. */
export type RemotePlayers = Record<string, RemotePlayerStatus>;
export type NativeRemotePlayState =
  | "Available" | "UnsupportedPlatform" | "RuntimeUnavailable" | "MissingKeys"
  | "MissingGame" | "MissingBaseGame" | "SourceNotReadOnly" | "AmbiguousMapping";
export type NativeRemotePlayCapability = {
  gameId: string; available: boolean; state: NativeRemotePlayState; message: string;
  emulator: string; desktopRecommended: boolean; checkedAt: string; automaticRestore: boolean;
  platform: string | null; player: string | null; supportsSavestates: boolean;
};
export type NativeRemotePlayerSession = {
  id: string; gameId: string; player: string; emulator: string; platform: string | null;
  launchUrl: string; externalUrl: string | null; createdAt: string; expiresAt: string;
  exactGameLaunch: boolean; saveMode: string;
};
export type NativeSaveDataResult = {
  id: string; sequence: number; sha256: string; length: number; capturedWhileRunning?: boolean;
};
export type NativeSaveDataRevision = {
  id: string; sequence: number; length: number; sha256: string; createdAt: string; current: boolean;
};
export type NativeSaveData = {
  entryId: string; revisionCount: number; revisions: NativeSaveDataRevision[];
};
export type WishlistItem = {
  id: string;
  gameId: string | null;
  title: string;
  platform: string | null;
  priority: "Low" | "Normal" | "High";
  notes: string | null;
  createdAt: string;
  updatedAt: string;
  version: number;
  status: "Interested" | "WaitingForRelease" | "WaitingForSale" | "Reserved" | "Acquired";
  desiredPrice: number | null; currentPrice: number | null; currency: string | null;
  storeName: string | null; storeUrl: string | null; edition: string | null; region: string | null;
  releaseDate: string | null; externalProvider: string | null; externalId: string | null; artworkUrl: string | null;
};
export type WishlistSummary = { total: number; highPriority: number; upcoming: number; priceDrops: number; acquired: number };
export type GameDiscoveryResponse = { configured: boolean; provider: string; message: string | null; results: { provider: string; externalId: string; title: string; platform: string | null; releaseDate: string | null; artworkUrl: string | null; storeUrl: string | null }[] };
export type ArtworkInfo = {
  source: "Uploaded" | "Library" | "Libretro" | "Nintendo" | "Steam" | "SteamDigital" |
    "PSXDataCenter" | "WorldOfGames" | "LaunchBox" | "Generated";
  contentType: string | null;
  length: number | null;
};
export type GameArtwork = {
  id: string; gameId: string; role: string; verificationStatus: string;
  source: string; provider: string | null; externalId: string | null; matchMethod: string;
    confidence: string; width: number | null; height: number | null; aspectRatio: number | null;
    length: number; sha256: string; qualityScore: number; retrievedAt: string; selected: boolean;
    platform?: string | null;
};
export type ArtworkReviewItem = { gameId: string; title: string; artwork: GameArtwork };
export type Release = {
  id: string;
  gameId: string;
  title: string;
  platform: string | null;
  region: string | null;
  revision: string | null;
  version: number;
  origin: "Scan" | "Manual";
};
export type Claim = {
  id: string;
  field: string;
  value: string;
  sourceType: string;
  confidence: string;
  manualLock: boolean;
  createdAt: string;
};
export type PlatformSummary = {
  platform: string;
  artifacts: number;
  bytes: number;
  games: number;
};
export type Review = {
  id: string;
  reason: string;
  severity: string;
  state: string;
  payloadJson: string;
  createdAt: string;
  resolvedAt: string | null;
  resolution: string | null;
};
export type PlatformPlayabilitySummary = { platform: string; supported: number; ready: number; blocked: number };
export type PlayabilitySummary = { supported: number; ready: number; blocked: number; unsupported: number; byPlatform: PlatformPlayabilitySummary[] };
export type ReviewGroup = {
  key: string;
  category: string;
  reason: string;
  severity: string;
  count: number;
  estimatedBytes: number;
  library: string | null;
  platform: string | null;
  pathPattern: string;
  oldestAt: string;
  newestAt: string;
  recommendedAction: string;
  reviewIds: string[];
  resolution?: string | null;
  resolvedAt?: string | null;
  totalCount?: number | null;
};
export type HealthData = {
  critical: number;
  warning: number;
  notice: number;
  unknown: number;
  missing: number;
  incompleteBundles: number;
  recentFindings: Finding[];
  worker?: { state: "Starting" | "Idle" | "Working" | "Stalled"; activity: string; lastProgressAt: string | null } | null;
  disk?: DiskSpaceStatus | null;
};
export type DiskVolumeStatus = { name: string; state: "Ok" | "Low" | "Critical" | "Unknown"; freeBytes: number | null; totalBytes: number | null };
export type InstalledEmulator = { key: string; name: string; version: string; source: string; platforms: string[]; sidecar: boolean; available: boolean };
export type EmulatorUpdateRequest = { state: "requested" | "working" | "opened" | "up-to-date" | "failed"; pullRequest: string | null; message: string | null; at: string | null };
export type EmulatorUpdate = { latest: string | null; updateAvailable: boolean; error: string | null; request: EmulatorUpdateRequest | null };
export type EmulatorUpdateOverview = { configured: boolean; checked: boolean; pullRequests: boolean; checkedAt: string | null; components: Record<string, EmulatorUpdate> };
export type EmulatorValues = Record<string, string>;
export type EmulatorOption = { key: string; label: string; help: string; values: { value: string; label: string }[] };
export type EmulatorPlatformSettings = { platform: string; emulator: string; configurable: boolean; values: EmulatorValues; version: number };
export type EmulatorSettingsOverview = { options: EmulatorOption[]; platforms: EmulatorPlatformSettings[] };
export type GameEmulatorSettings = { gameId: string; platform: string | null; configurable: boolean; values: EmulatorValues; inherited: EmulatorValues; version: number };
export type DiskSpaceStatus = { state: "Ok" | "Low" | "Critical" | "Unknown"; volumes: DiskVolumeStatus[] };
export type Scan = {
  id: string;
  libraryId: string;
  mode: string;
  state: string;
  stage: string;
  itemsCompleted: number;
  itemsTotal: number | null;
  bytesCompleted: number;
  bytesTotal: number | null;
  error: string | null;
  createdAt?: string;
  startedAt?: string | null;
  finishedAt?: string | null;
  newItems: number;
  changedItems: number;
  movedItems: number;
  deletedItems: number;
};
export type BackgroundJob = {
  id: string;
  kind: string;
  state: string;
  itemsCompleted: number;
  itemsTotal: number | null;
  attempts: number;
  maxAttempts: number;
  scheduledAt: string;
  createdAt: string;
  updatedAt: string;
  leaseUntil: string | null;
  error: string | null;
};
export type Snapshot = {
  id: string;
  name: string;
  schemaVersion: string;
  applicationVersion: string;
  createdAt: string;
  items: { relativePath: string; size: number; sha256: string }[];
};
export type CatalogSource = {
  id: string;
  name: string;
  format: string;
  version: string;
  sha256: string | null;
  state: string;
  importedAt: string;
  entryCount: number;
};
export type ProviderSnapshot = {
  id: string;
  provider: string;
  version: string;
  state: string;
  eTag: string | null;
  sha256: string;
  retrievedAt: string;
  expiresAt: string;
  lastSuccessfulSyncAt: string | null;
  error: string | null;
};
export type OperationalMetrics = {
  capturedAt: string;
  jobs: { queued: number; active: number; failed: number; total: number };
  scans: { active: number; failed: number; averageItemsPerSecond: number };
  review: { groups: number; items: number; estimatedBytes: number };
  artwork: { needingReview: number; averageQuality: number };
  providers: { configured: number; degraded: number; lastSuccessfulSync: string | null };
};
export type StorageData = {
  totalBytes: number;
  duplicateBytes: number;
  platforms: PlatformSummary[];
  libraries: {
    libraryId: string;
    name: string;
    artifacts: number;
    bytes: number;
    missing: number;
  }[];
};
export type OperationalSettings = {
  reviewRetentionDays: number;
  auditRetentionDays: number;
  exportRetentionDays: number;
  defaultPageSize: number;
  defaultScanMode: string;
  backupIntervalHours: number;
  backupRetentionCount: number;
  hashBacklogEnabled: boolean;
  hashRateMegabytesPerSecond: number;
  maintenanceWindowStartHour: number;
  maintenanceWindowEndHour: number;
  nightlyScanEnabled: boolean;
  version: number;
  updatedAt: string;
};
export type CatalogHealth = {
  state: "Healthy" | "Degraded" | "Offline" | "NotConfigured";
  providers: { id: string; name: string; configured: boolean; state: string; lastSuccessfulSyncAt: string | null; expiresAt: string | null; expired: boolean; message: string | null }[];
  catalogs: { name: string; format: string; version: string; entries: number; importedAt: string; ageDays: number }[];
  issues: string[];
};
export type DuplicateGameGroup = {
  titleKey: string;
  title: string;
  suggestedSurvivorId: string;
  games: { id: string; title: string; origin: string; version: number; artifacts: number; platforms: string[]; manualClaims: number; onWishlist: boolean; hasUserState: boolean; operatorArtwork: number }[];
};
export type GameMergePreview = {
  survivorId: string;
  mergedIds: string[];
  title: string;
  artifacts: number;
  releases: number;
  claims: number;
  artwork: number;
  saveData: number;
  conflicts: string[];
  notes: string[];
};
export type GameMergeSummary = {
  id: string;
  survivorId: string;
  mergedIds: string[];
  title: string;
  actor: string;
  createdAt: string;
  undoneAt: string | null;
};
export type ReviewGroupPreview = {
  reviews: number;
  artifacts: number;
  bytes: number;
  libraries: string[];
  platforms: string[];
  samplePaths: string[];
  alreadyResolved: number;
};
export type ReviewOperationSummary = {
  id: string;
  resolution: string;
  actor: string;
  createdAt: string;
  undoneAt: string | null;
  bulkAction: string | null;
  scopePattern: string | null;
  reviews: number;
};
export type HashBacklogStatus = {
  files: number;
  bytes: number;
  job: { id: string; state: string; itemsCompleted: number; itemsTotal: number | null; updatedAt: string } | null;
};
export type BackupInventory = {
  enabled: boolean;
  directory: string | null;
  items: { name: string; size: number; createdAt: string; sha256: string | null }[];
};
export type Capabilities = {
  offlineCore: boolean;
  telemetry: boolean;
  sourceMutation: boolean;
  executableLaunch: boolean;
  browserPlay?: {
    provider: string; perGameDetection: boolean; sourceStreaming: boolean; explicitActionRequired: boolean;
    releaseQualified?: { platform: string; core: string; extensions: string[] }[];
    bundledNotReleaseQualified?: { platform: string; core: string; extensions: string[] }[];
  };
  collections?: boolean;
  smartCollections?: boolean;
  tags?: boolean;
  personalGameState?: boolean;
  gameRelationships?: boolean;
  richMedia?: { externalHttps: boolean; appOwnedUploads: boolean; sourceLibraryMutation: boolean };
  gameDataVault?: { saves: boolean; saveStates: boolean; immutableRevisions: boolean; maximumUploadBytes: number; sourceLibrarySync: boolean };
  achievements?: boolean;
  metadataProviders?: ProviderDescriptor[];
  wishlist?: {
    onlineDiscovery: boolean;
    discoveryProvider: string | null;
    manualPriceTracking: boolean;
    automaticRetailPrices: boolean;
    localArtworkUpload: boolean;
    scanReconciliation: boolean;
  };
  formats: { id: string; level: string; supported: boolean; version: string }[];
};
export type FirmwareAsset = {
  id: string; platform: string; slot: string; kind: string; fileName: string;
  length: number; sha256Prefix: string; selected: boolean; createdAt: string; version: number;
};
export type FirmwareStatus = {
  platform: string; slot: string; kind: string; label: string; runtimeState: string;
  browserDelivery: boolean; maximumBytes: number; extensions: string[]; asset: FirmwareAsset | null;
};
export type Page<T> = {
  items: T[];
  total: number;
  pageNumber: number;
  pageSize: number;
};

/** ADR 0101 phase 1: the ROM organisation proposal. Read-only; nothing moves. */
export type RomMove = { artifactId: string; libraryId: string; from: string; to: string; platform: string; gameId: string; title: string; reason: string };
export type RomReviewFile = { artifactId: string; path: string };
export type RomReview = { libraryId: string; platform: string | null; folder: string; gameId: string | null; title: string | null; reason: string; fileCount: number; files: RomReviewFile[] };
export type RomPlatformSummary = { libraryId: string; platform: string; consoleFolder: string; files: number; moves: number; review: number };
export type RomOrganisationPlan = { digest: string; generatedAt: string; moves: RomMove[]; review: RomReview[]; summary: RomPlatformSummary[] };
