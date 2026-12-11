using System.Diagnostics;
using System.Text;
using Ludarium.Domain;

namespace Ludarium.Application;

public sealed class ScanCoordinator(ILudariumStore store, IReadOnlyLibraryFileSystem files, StringComparer pathComparer) : IScanCoordinator
{
    /// <summary>
    /// Progress is persisted, and pause or cancel requests are read, at least once per this many
    /// files. Polling the control record and rewriting progress for every file doubled the database
    /// work of a large scan.
    /// </summary>
    public const int ControlIntervalItems = 250;

    /// <summary>Progress is persisted, and control requests are read, at least this often.</summary>
    public static readonly TimeSpan ControlInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Relative paths compare as the host filesystem does. Unraid and Linux mounts are case-sensitive,
    /// so <c>Game.zip</c> and <c>game.zip</c> are two files; folding them together marked one of them
    /// missing on every scan.
    /// </summary>
    public static StringComparer PlatformPathComparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public ScanCoordinator(ILudariumStore store, IReadOnlyLibraryFileSystem files)
        : this(store, files, PlatformPathComparer)
    {
    }

    public Task<ScanRun> RequestAsync(Guid libraryId, ScanMode mode, string? idempotencyKey, CancellationToken cancellationToken) =>
        store.CreateScanAsync(libraryId, mode, idempotencyKey, cancellationToken);

    public async Task CancelAsync(Guid scanId, CancellationToken cancellationToken)
    {
        // A finished scan stays finished; the store only applies the request to an active one.
        var result = await store.ControlScanAsync(scanId, ScanControl.Cancel, cancellationToken);
        if (result.Outcome == ScanControlOutcome.NotFound) throw new KeyNotFoundException("Scan not found.");
    }

    public async Task ExecuteAsync(Guid scanId, CancellationToken cancellationToken)
    {
        var scan = await store.GetScanAsync(scanId, cancellationToken) ?? throw new KeyNotFoundException("Scan not found.");
        if (scan.State is ScanState.Completed or ScanState.Cancelled) return;
        if (scan.CancellationRequested)
        {
            await store.UpdateScanAsync(scan with { State = ScanState.Cancelled, Stage = "Cancelled", FinishedAt = DateTimeOffset.UtcNow }, cancellationToken);
            return;
        }
        var root = await store.GetLibraryAsync(scan.LibraryId, cancellationToken) ?? throw new InvalidOperationException("Library no longer exists.");
        try
        {
            if (!root.Enabled)
                throw new InvalidOperationException("Scan stopped: this library is dormant. Enable it before scanning.");
            // A scan interrupted by a host restart traverses the library again from the start. What it
            // committed stays committed: unchanged files are recognised and not rehashed, and the
            // new/changed/moved counters already account for them. Only the traversal position restarts.
            var resuming = scan.State != ScanState.Queued;
            scan = scan with
            {
                State = ScanState.Verifying,
                Stage = "Verifying root",
                StartedAt = scan.StartedAt ?? DateTimeOffset.UtcNow,
                ItemsCompleted = resuming ? 0 : scan.ItemsCompleted,
                BytesCompleted = resuming ? 0 : scan.BytesCompleted
            };
            await store.UpdateScanAsync(scan, cancellationToken);
            var verification = files.Verify(root.Path);
            var verifiedRoot = root with { IsAvailable = verification.Available, IsReadOnly = verification.IsReadOnly, HasEntries = verification.HasEntries, LastVerifiedAt = DateTimeOffset.UtcNow };
            await store.UpsertLibraryAsync(verifiedRoot, cancellationToken);
            if (HealthRules.EvaluateRoot(verifiedRoot) is { } rootHealth)
                await store.AddFindingAsync(new(DeterministicGuid(root.Id, rootHealth.Category, "root-health"), rootHealth.Category, rootHealth.Severity, rootHealth.Message, null, null, DateTimeOffset.UtcNow), cancellationToken);
            if (!verification.Available) throw new IOException(verification.Message);
            if (verification.HasEntries == false)
            {
                var stored = (await store.GetStorageSummaryAsync(cancellationToken)).Libraries
                    .FirstOrDefault(item => item.LibraryId == root.Id);
                var presentArtifacts = stored is null ? 0 : stored.Artifacts - stored.Missing;
                if (presentArtifacts > 0)
                    throw new IOException($"Scan stopped: the source is empty while {presentArtifacts} catalog artifacts remain present. Restore or populate the mount, verify it, and retry.");
            }

            scan = scan with { State = ScanState.Discovering, Stage = "Discovering files" };
            await store.UpdateScanAsync(scan, cancellationToken);
            var observed = new HashSet<string>(pathComparer);
            // Artifacts this pass left Unknown. Their review and finding are raised only after the
            // bundles have been reconciled, so a volume or payload that belongs to a recognised set
            // never gets a question of its own. The list is bounded by the number of unknown files.
            var pendingUnknown = new List<Artifact>();
            var itemsSinceCheckpoint = 0;
            var lastCheckpoint = Stopwatch.GetTimestamp();
            // Persists progress and reads pause/cancel requests at most every ControlIntervalItems
            // files or ControlInterval, and always when forced at a stage boundary. Returns true when
            // the scan was cancelled and has been recorded as such.
            async Task<bool> CheckpointAsync(bool force)
            {
                if (!force && ++itemsSinceCheckpoint < ControlIntervalItems &&
                    Stopwatch.GetElapsedTime(lastCheckpoint) < ControlInterval)
                    return false;
                var latest = await store.UpdateScanProgressAsync(scan, cancellationToken);
                while (latest?.State == ScanState.Paused && !latest.CancellationRequested)
                {
                    await Task.Delay(500, cancellationToken);
                    latest = await store.GetScanAsync(scanId, cancellationToken);
                }
                itemsSinceCheckpoint = 0;
                lastCheckpoint = Stopwatch.GetTimestamp();
                if (latest?.CancellationRequested != true) return false;
                await store.UpdateScanAsync(ScanProgress.Merge(latest, scan) with
                {
                    State = ScanState.Cancelled,
                    Stage = "Cancelled",
                    FinishedAt = DateTimeOffset.UtcNow
                }, cancellationToken);
                return true;
            }
            await foreach (var file in files.EnumerateAsync(root, cancellationToken))
            {
                observed.Add(file.RelativePath);
                var existing = await store.FindByPathAsync(root.Id, file.RelativePath, cancellationToken);
                if (LibraryContentPolicy.IdentifyNonGamePath(file.RelativePath) is { } nonGame)
                {
                    if (existing?.State != ArtifactState.Ignored || existing.MediaType != MediaType.SupportFile)
                    {
                        var evidence = new Evidence("content.role", nonGame.Evidence, "library-content-policy", "1",
                            Confidence.Deterministic, DateTimeOffset.UtcNow);
                        if (existing is not null)
                            await store.MarkArtifactIgnoredAsync(existing.Id, existing.Version + 1, evidence, cancellationToken);
                        else
                        {
                            var ignored = new Artifact(Guid.NewGuid(), root.Id, file.RelativePath, file.Size,
                                file.ModifiedAt, ArtifactState.Ignored, MediaType.SupportFile, Confidence.Deterministic,
                                null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null, 1);
                            await store.UpsertArtifactAsync(ignored, null, [evidence], cancellationToken);
                            scan = scan with { NewItems = scan.NewItems + 1 };
                        }
                    }
                    scan = scan with
                    {
                        ItemsCompleted = scan.ItemsCompleted + 1,
                        BytesCompleted = scan.BytesCompleted + file.Size,
                        Checkpoint = file.RelativePath,
                        Stage = "Classifying and hashing"
                    };
                    if (await CheckpointAsync(force: false)) return;
                    continue;
                }
                // A file that was missing and has come back must be recorded as present again, and an
                // integrity scan rehashes regardless of timestamps (docs/design/scan-engine.md): content can
                // change while its size and modification time stay the same.
                var restored = existing?.State == ArtifactState.Missing;
                var sameBytes = scan.Mode != ScanMode.Integrity && !restored &&
                    existing is not null && existing.Size == file.Size && existing.ModifiedAt == file.ModifiedAt && existing.ContentBlobId is not null;
                // An artifact an earlier scan could not identify is classified again from its header on
                // every scan, so improved rules reach it without rehashing bytes that did not change.
                var unchanged = sameBytes && existing!.MediaType != MediaType.Unknown;
                if (!unchanged)
                {
                    await using var stream = await files.OpenReadAsync(root, file.RelativePath, cancellationToken);
                    const int maxHeaderBytes = 66 * 1024;
                    var header = new byte[Math.Min(maxHeaderBytes, (int)Math.Min(file.Size, maxHeaderBytes))];
                    var read = await stream.ReadAsync(header, cancellationToken);
                    stream.Position = 0;
                    var platformHint = ArtifactAnalysis.InferPlatformHint(root.Name, root.Path, file.RelativePath);
                    var classification = ArtifactAnalysis.Classify(file.RelativePath, header.AsSpan(0, read), platformHint);
                    var inspectionEvidence = classification.Evidence.ToList();
                    if (restored)
                        inspectionEvidence.Add(new("presence.restored", $"scan:{scan.Id:N}", "scan-reconciliation", "1",
                            Confidence.Deterministic, DateTimeOffset.UtcNow));
                    if (classification.MediaType == MediaType.DiscImage &&
                        Path.GetExtension(file.RelativePath).Equals(".iso", StringComparison.OrdinalIgnoreCase))
                    {
                        var disc = await DiscImageAnalysis.InspectIsoAsync(stream, cancellationToken);
                        inspectionEvidence.AddRange(disc.Evidence);
                        if (disc.Platform is not null)
                        {
                            for (var index = 0; index < inspectionEvidence.Count; index++)
                                if (inspectionEvidence[index].Kind == "directory.platform")
                                    inspectionEvidence[index] = inspectionEvidence[index] with { Confidence = Confidence.Medium };
                            if (platformHint is not null && !platformHint.Equals(disc.Platform, StringComparison.OrdinalIgnoreCase))
                                inspectionEvidence.Add(new("platform.conflict", $"directory:{platformHint};disc:{disc.Platform}",
                                    "builtin-iso9660", "1", Confidence.High, DateTimeOffset.UtcNow));
                            classification = classification with
                            {
                                Platform = disc.Platform,
                                Confidence = disc.Confidence,
                                Supported = true,
                                Capability = "classify:iso9660-platform"
                            };
                        }
                        stream.Position = 0;
                    }
                    if (classification.MediaType == MediaType.DiscImage &&
                        Path.GetExtension(file.RelativePath).Equals(".pbp", StringComparison.OrdinalIgnoreCase))
                    {
                        var disc = await DiscImageAnalysis.InspectPbpAsync(stream, cancellationToken);
                        inspectionEvidence.AddRange(disc.Evidence);
                        if (disc.Platform is not null)
                        {
                            for (var index = 0; index < inspectionEvidence.Count; index++)
                                if (inspectionEvidence[index].Kind == "directory.platform")
                                    inspectionEvidence[index] = inspectionEvidence[index] with { Confidence = Confidence.Medium };
                            if (platformHint is not null && !platformHint.Equals(disc.Platform, StringComparison.OrdinalIgnoreCase))
                                inspectionEvidence.Add(new("platform.conflict", $"directory:{platformHint};disc:{disc.Platform}",
                                    "builtin-pbp", "1", Confidence.High, DateTimeOffset.UtcNow));
                            classification = classification with
                            {
                                Platform = disc.Platform,
                                Confidence = disc.Confidence,
                                Supported = true,
                                Capability = "classify:pbp-platform"
                            };
                        }
                        stream.Position = 0;
                    }
                    if (classification.MediaType == MediaType.WindowsPackage && Path.GetExtension(file.RelativePath).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        try { inspectionEvidence.AddRange(WindowsPackageAnalysis.InspectPe(stream).Evidence); }
                        catch (BadImageFormatException) { inspectionEvidence.Add(new("pe.inspection", "invalid-or-truncated", "pe-reader", "1", Confidence.Deterministic, DateTimeOffset.UtcNow)); }
                        stream.Position = 0;
                    }
                    if (classification.MediaType == MediaType.WindowsPackage && Path.GetExtension(file.RelativePath).Equals(".msi", StringComparison.OrdinalIgnoreCase))
                    {
                        var msiPath = Path.Combine(root.Path, file.RelativePath);
                        try
                        {
                            var summary = WindowsPackageAnalysis.InspectMsiSummary(msiPath);
                            inspectionEvidence.AddRange(summary.Select(item => new Evidence($"msi.summary.{item.Key}", item.Value,
                                "ole-property-set", "1", Confidence.Deterministic, DateTimeOffset.UtcNow)));
                        }
                        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or OpenMcdf.FileFormatException)
                        {
                            inspectionEvidence.Add(new("msi.inspection", "invalid-or-truncated", "ole-property-set", "1",
                                Confidence.Deterministic, DateTimeOffset.UtcNow));
                        }
                        try
                        {
                            var database = MsiDatabaseAnalysis.Inspect(msiPath, cancellationToken);
                            inspectionEvidence.AddRange(database.Properties.Select(item => new Evidence($"msi.property.{item.Key}", item.Value,
                                "msi-database", "1", Confidence.Deterministic, DateTimeOffset.UtcNow)));
                            inspectionEvidence.Add(new("msi.files", database.Files.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                "msi-database", "1", Confidence.Deterministic, DateTimeOffset.UtcNow));
                            foreach (var cabinet in database.Cabinets)
                                inspectionEvidence.Add(new("msi.cabinet", $"{(cabinet.Embedded ? "embedded" : "external")}:{cabinet.Cabinet}:{cabinet.LastSequence}",
                                    "msi-database", "1", Confidence.Deterministic, DateTimeOffset.UtcNow));
                            foreach (var finding in database.Findings)
                                inspectionEvidence.Add(new("msi.finding", finding, "msi-database", "1", Confidence.Deterministic, DateTimeOffset.UtcNow));
                        }
                        catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or OpenMcdf.FileFormatException)
                        {
                            inspectionEvidence.Add(new("msi.database.inspection", "invalid-truncated-or-unsupported", "msi-database", "1",
                                Confidence.Deterministic, DateTimeOffset.UtcNow));
                        }
                    }
                    HashResult? hashes = null;
                    // An integrity scan is an explicit operator request for cryptographic evidence.
                    // OnDemand is deliberately cheap for normal deep scans, but must never turn an
                    // integrity run into a no-op.
                    if (!sameBytes && (scan.Mode == ScanMode.Integrity || (scan.Mode != ScanMode.Quick && root.HashPolicy != HashPolicy.OnDemand)))
                        hashes = await ArtifactAnalysis.HashAsync(stream, root.HashPolicy == HashPolicy.CatalogCompatible, cancellationToken);

                    var moved = hashes is null ? null : await store.FindByHashAsync(root.Id, file.Size, hashes.Sha256, cancellationToken);
                    // Identical bytes are only a move when the earlier path is gone. A second copy next to
                    // a present original is a separate artifact; adopting the original's identity would
                    // silently merge the two records.
                    if (moved is not null && existing is null && await IsStillPresentAsync(root, moved, observed, cancellationToken))
                        moved = null;
                    var id = existing?.Id ?? moved?.Id ?? Guid.NewGuid();
                    if (existing is null)
                        scan = moved is null
                            ? scan with { NewItems = scan.NewItems + 1 }
                            : scan with { MovedItems = scan.MovedItems + 1 };
                    ArchiveInspection? archiveInspection = null;
                    var archiveExtension = Path.GetExtension(file.RelativePath);
                    if (root.InspectArchives && scan.Mode != ScanMode.Quick && classification.MediaType == MediaType.Archive &&
                        (archiveExtension.Equals(".zip", StringComparison.OrdinalIgnoreCase) || archiveExtension.Equals(".7z", StringComparison.OrdinalIgnoreCase)))
                    {
                        try
                        {
                            stream.Position = 0;
                            archiveInspection = archiveExtension.Equals(".7z", StringComparison.OrdinalIgnoreCase)
                                ? ArchiveAnalysis.InspectSevenZip(id, stream, cancellationToken: cancellationToken)
                                : ArchiveAnalysis.InspectZip(id, stream, cancellationToken: cancellationToken);
                            inspectionEvidence.Add(new("archive.members", archiveInspection.Members.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                archiveExtension.Equals(".7z", StringComparison.OrdinalIgnoreCase) ? "7z-header" : "zip-central-directory", "1", Confidence.Deterministic, DateTimeOffset.UtcNow));
                        }
                        catch (Exception exception) when (exception is InvalidDataException or FormatException)
                        {
                            inspectionEvidence.Add(new("archive.inspection", "invalid-or-truncated", archiveExtension.Equals(".7z", StringComparison.OrdinalIgnoreCase) ? "7z-header" : "zip-central-directory", "1",
                                Confidence.Deterministic, DateTimeOffset.UtcNow));
                        }
                    }
                    var content = hashes is null ? null : new ContentBlob(Guid.NewGuid(), file.Size, hashes.Sha256,
                        NullIfEmpty(hashes.Sha1), NullIfEmpty(hashes.Crc32), DateTimeOffset.UtcNow);
                    var artifact = new Artifact(id, root.Id, file.RelativePath, file.Size, file.ModifiedAt, ArtifactState.Present,
                        classification.MediaType, classification.Confidence, content?.Id ?? existing?.ContentBlobId,
                        existing?.FirstSeenAt ?? moved?.FirstSeenAt ?? DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                        classification.Evidence.FirstOrDefault(x => x.Kind == "signature")?.Value, classification.Platform,
                        (existing?.Version ?? moved?.Version ?? 0) + 1, hashes?.Sha256 ?? existing?.Sha256);
                    if (await store.GetArtifactOverrideAsync(id, cancellationToken) is { } manual)
                    {
                        artifact = artifact with
                        {
                            State = manual.Ignore ? ArtifactState.Ignored : artifact.State,
                            MediaType = manual.MediaType ?? artifact.MediaType,
                            Platform = manual.Platform ?? artifact.Platform,
                            Confidence = Confidence.Deterministic
                        };
                        inspectionEvidence.Add(new("classification.manual-override", manual.Ignore ? "ignored" : manual.Platform ?? manual.MediaType?.ToString() ?? "applied",
                            "operator", "1", Confidence.Deterministic, manual.CreatedAt));
                    }
                    // Re-reading the header of a still-unknown file found nothing new: the stored record
                    // already says so, and rewriting it would only bump its version on every scan.
                    var stillUnknown = sameBytes && artifact.MediaType == MediaType.Unknown &&
                        artifact.State == existing!.State && artifact.Platform == existing.Platform;
                    if (!stillUnknown)
                    {
                        if (existing?.Sha256 is { } previousHash && hashes is not null && !previousHash.Equals(hashes.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            scan = scan with { ChangedItems = scan.ChangedItems + 1 };
                            await store.AddFindingAsync(new(Guid.NewGuid(), "ChangedVerifiedContent", Severity.Critical,
                                "Verified content changed at an existing artifact path.", artifact.Id, null, DateTimeOffset.UtcNow), cancellationToken);
                        }
                        await store.UpsertArtifactAsync(artifact, content, inspectionEvidence, cancellationToken);
                        if (archiveInspection is not null)
                        {
                            await store.ReplaceArchiveMembersAsync(artifact.Id, archiveInspection.Members, cancellationToken);
                            foreach (var finding in archiveInspection.Findings)
                                await store.AddFindingAsync(new(DeterministicGuid(artifact.Id, finding, "archive-health"), "ArchiveSafety", Severity.Warning,
                                    finding, artifact.Id, null, DateTimeOffset.UtcNow), cancellationToken);
                        }
                        // The unknown-content finding waits for bundle reconciliation, like the review.
                        if (artifact.MediaType != MediaType.Unknown && HealthRules.EvaluateArtifact(artifact) is { } artifactHealth)
                            await store.AddFindingAsync(new(DeterministicGuid(artifact.Id, artifactHealth.Category, "artifact-health"), artifactHealth.Category, artifactHealth.Severity, artifactHealth.Message, artifact.Id, null, DateTimeOffset.UtcNow), cancellationToken);
                    }
                    if (artifact.MediaType == MediaType.Unknown && artifact.State != ArtifactState.Ignored)
                        pendingUnknown.Add(artifact);
                    else if (artifact.MediaType != MediaType.Unknown && (existing is not null || moved is not null))
                        // Only the deterministic review a scan raised for this artifact; an operator's
                        // resolution or deferral is never overridden.
                        await store.ResolveSystemReviewAsync(ReviewIdentity.UnknownContent(artifact.Id), ReviewIdentity.SystemReclassified, cancellationToken);
                }
                scan = scan with
                {
                    ItemsCompleted = scan.ItemsCompleted + 1,
                    BytesCompleted = scan.BytesCompleted + file.Size,
                    Checkpoint = file.RelativePath,
                    Stage = "Classifying and hashing"
                };
                if (await CheckpointAsync(force: false)) return;
            }
            scan = scan with { Stage = "Reconciling" };
            if (await CheckpointAsync(force: true)) return;
            var directories = observed.GroupBy(x => (Path.GetDirectoryName(x) ?? string.Empty).Replace('\\', '/'), pathComparer)
                .ToDictionary(group => group.Key, group => group.Order(StringComparer.OrdinalIgnoreCase).ToArray(), pathComparer);
            // Artifacts whose unknown-content question a bundle answered: a member of a recognised set
            // is classified by its role, and a volume of an incomplete set is covered by the set's review.
            var settled = new HashSet<Guid>();
            await DetectDescriptorBundlesAsync(root, observed, settled, cancellationToken);
            await DetectWindowsBundlesAsync(root, directories, settled, cancellationToken);
            await DetectArchiveSetsAsync(root, directories, settled, cancellationToken);
            await DetectTitleSidecarsAsync(root, directories, settled, cancellationToken);
            await DetectExtractedTitlesAsync(root, directories, settled, cancellationToken);
            foreach (var unknown in pendingUnknown.Where(item => !settled.Contains(item.Id)))
            {
                var health = HealthRules.UnknownContent;
                await store.AddFindingAsync(new(ReviewIdentity.UnknownContentFinding(unknown.Id), health.Category,
                    health.Severity, health.Message, unknown.Id, null, DateTimeOffset.UtcNow), cancellationToken);
                await store.AddReviewAsync(new(ReviewIdentity.UnknownContent(unknown.Id), "Unknown content", Severity.Notice, ReviewState.Open,
                    System.Text.Json.JsonSerializer.Serialize(new { unknown.Id, unknown.RelativePath }), DateTimeOffset.UtcNow), cancellationToken);
            }
            // Missing reconciliation is only reached after positive root verification and complete traversal.
            var deleted = await store.MarkMissingExceptAsync(root.Id, observed, DateTimeOffset.UtcNow, cancellationToken);
            scan = scan with { DeletedItems = deleted };
            // Questions and findings whose condition no longer holds, including those earlier versions
            // never closed, are settled with system provenance.
            await store.ResolveSettledUnknownContentReviewsAsync(root.Id, cancellationToken);
            await store.RetireSettledUnknownContentFindingsAsync(root.Id, cancellationToken);
            await store.SynchronizeDiscoveredGamesAsync(root.Id, cancellationToken);
            await store.ReconcileWishlistAsync("scan-reconciliation", cancellationToken);
            await store.UpdateScanAsync(scan with { State = ScanState.Completed, Stage = "Complete", FinishedAt = DateTimeOffset.UtcNow }, cancellationToken);
            await store.EnqueueJobAsync("ArtworkEnrichment", "{}", $"artwork:scan:{scan.Id:N}", cancellationToken);
            await store.EnqueueJobAsync("MetadataEnrichment", "{}", $"metadata:scan:{scan.Id:N}", cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The host is stopping (a deploy, restart or container stop), not the operator. Persist the
            // checkpoint and keep the scan's runnable state so the worker resumes it after the restart.
            // The progress write keeps any pause or cancel request recorded meanwhile; an operator's
            // cancel request is finalised as Cancelled when the worker picks the scan up again.
            await store.UpdateScanProgressAsync(scan with { Stage = ScanRuns.InterruptedStage }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            await store.UpdateScanAsync(scan with { State = ScanState.Failed, Stage = "Failed", Error = ex.Message, FinishedAt = DateTimeOffset.UtcNow }, CancellationToken.None);
        }
    }

    private async Task DetectDescriptorBundleAsync(LibraryRoot root, Artifact artifact, HashSet<Guid> settled, CancellationToken cancellationToken)
    {
        var ext = Path.GetExtension(artifact.RelativePath);
        if (!ext.Equals(".cue", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".m3u", StringComparison.OrdinalIgnoreCase)) return;
        await using var stream = await files.OpenReadAsync(root, artifact.RelativePath, cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8, true, 4096, leaveOpen: false);
        var text = await reader.ReadToEndAsync(cancellationToken);
        var refs = ext.Equals(".cue", StringComparison.OrdinalIgnoreCase) ? ArtifactAnalysis.ParseCueReferences(text) : ArtifactAnalysis.ParseM3uReferences(text);
        var members = new List<BundleMember> { new(artifact.Id, "descriptor", 0, true, "explicit descriptor") };
        var memberArtifacts = new List<(Artifact Artifact, string Role)>();
        var findings = new List<string>();
        var directory = Path.GetDirectoryName(artifact.RelativePath) ?? string.Empty;
        var sequence = 1;
        foreach (var reference in refs)
        {
            if (!ArtifactAnalysis.IsSafeRelativeReference(reference)) { findings.Add($"Reference escapes the library boundary: {reference}"); continue; }
            var relative = Path.GetRelativePath(root.Path, files.ResolveContainedPath(root, Path.Combine(directory, reference))).Replace('\\', '/');
            var target = await store.FindByPathAsync(root.Id, relative, cancellationToken);
            if (target is null && ext.Equals(".cue", StringComparison.OrdinalIgnoreCase))
            {
                target = await store.FindByPathAsync(root.Id, relative + ".ecm", cancellationToken);
                if (target is not null)
                {
                    members.Add(new(target.Id, "encoded track", sequence++, true,
                        $"exact ECM sidecar for {reference}"));
                    findings.Add($"Referenced track is present as legacy ECM content and needs derived-cache conversion for playback: {reference}.ecm");
                    continue;
                }
            }
            if (target is null) findings.Add($"Referenced file was not found: {reference}");
            else
            {
                var role = ext.Equals(".m3u", StringComparison.OrdinalIgnoreCase) ? "disc" : "track";
                members.Add(new(target.Id, role, sequence++, true, reference));
                memberArtifacts.Add((target, role));
            }
        }
        var onlyConvertibleEcm = findings.Count > 0 && findings.All(finding =>
            finding.StartsWith("Referenced track is present as legacy ECM content", StringComparison.Ordinal));
        var state = findings.Count == 0 ? BundleState.Complete
            : onlyConvertibleEcm ? BundleState.CompleteWithWarnings : BundleState.Incomplete;
        var bundleId = DeterministicGuid(root.Id, artifact.RelativePath, "descriptor-bundle");
        var bundle = new Bundle(bundleId, ext.Equals(".cue", StringComparison.OrdinalIgnoreCase) ? BundleKind.CueBin : BundleKind.MultiDisc,
            Path.GetFileNameWithoutExtension(artifact.RelativePath), state, members, findings);
        await store.AddBundleAsync(bundle, cancellationToken);
        // A track or disc an explicit descriptor names is disc content of the descriptor's platform.
        // The ECM-encoded track is left alone: it still needs conversion before it is playable.
        if (state is BundleState.Complete or BundleState.CompleteWithWarnings)
            foreach (var (member, role) in memberArtifacts)
                await SettleMemberAsync(member, bundle, role, MediaType.DiscImage, artifact.Platform ?? member.Platform, Confidence.High, settled, cancellationToken);
        if (HealthRules.EvaluateBundle(bundle) is { } bundleHealth)
            await store.AddFindingAsync(new(DeterministicGuid(bundleId, bundleHealth.Category, "bundle-health"), bundleHealth.Category, bundleHealth.Severity, bundleHealth.Message, null, bundleId, DateTimeOffset.UtcNow), cancellationToken);
        if (state == BundleState.Incomplete)
            await store.AddReviewAsync(new(ReviewIdentity.IncompleteDescriptorBundle(bundleId), "Incomplete bundle", Severity.Warning, ReviewState.Open,
                System.Text.Json.JsonSerializer.Serialize(new { artifact.Id, findings }), DateTimeOffset.UtcNow), cancellationToken);
        else
            await store.ResolveSystemReviewAsync(ReviewIdentity.IncompleteDescriptorBundle(bundleId), ReviewIdentity.SystemBundleComplete, cancellationToken);
    }

    private async Task DetectDescriptorBundlesAsync(LibraryRoot root, IReadOnlySet<string> observed, HashSet<Guid> settled, CancellationToken cancellationToken)
    {
        foreach (var path in observed.Where(x => Path.GetExtension(x).Equals(".cue", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(x).Equals(".m3u", StringComparison.OrdinalIgnoreCase)))
            if (await store.FindByPathAsync(root.Id, path, cancellationToken) is { } artifact)
                await DetectDescriptorBundleAsync(root, artifact, settled, cancellationToken);
    }

    private async Task DetectWindowsBundlesAsync(LibraryRoot root, IReadOnlyDictionary<string, string[]> directories, HashSet<Guid> settled, CancellationToken cancellationToken)
    {
        foreach (var directory in directories)
        {
            var paths = directory.Value;
            var executables = paths.Where(x => Path.GetExtension(x).Equals(".exe", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(x).Equals(".msi", StringComparison.OrdinalIgnoreCase)).ToArray();
            var named = executables.Where(x => Path.GetFileNameWithoutExtension(x).Contains("setup", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileNameWithoutExtension(x).Contains("install", StringComparison.OrdinalIgnoreCase)).ToArray();
            var payloads = paths.Where(x => new[] { ".bin", ".cab", ".dat" }.Contains(Path.GetExtension(x), StringComparer.OrdinalIgnoreCase)).ToArray();
            var repackPayloads = payloads.Any(WindowsPackageAnalysis.IsRepackPayload);
            // A repacker's payload names identify the folder as an installer: the one executable beside
            // them is its bootstrapper whatever it is called (ElAmigos names it after the release), and
            // without any executable the installer is missing.
            var soleInstaller = named.Length == 0 && repackPayloads && executables.Length == 1;
            var primaries = soleInstaller ? executables : named;
            if (payloads.Length == 0 || (primaries.Length == 0 && !repackPayloads)) continue;
            var bundleId = DeterministicGuid(root.Id, directory.Key, "windows-installer");
            var members = new List<BundleMember>();
            var memberArtifacts = new List<(Artifact Artifact, string Role)>();
            string? platform = null;
            foreach (var primary in primaries)
                if (await store.FindByPathAsync(root.Id, primary, cancellationToken) is { } artifact)
                {
                    members.Add(new(artifact.Id, "bootstrapper", members.Count, true,
                        soleInstaller ? "only executable beside repack payloads" : "installer filename and neighboring payloads"));
                    platform ??= artifact.Platform;
                }
            foreach (var payload in payloads)
                if (await store.FindByPathAsync(root.Id, payload, cancellationToken) is { } artifact)
                {
                    members.Add(new(artifact.Id, "required payload", members.Count, true, "same-directory installer payload pattern"));
                    memberArtifacts.Add((artifact, "required payload"));
                }
            // Repackers ship verification scripts, shortcuts, settings, checksum lists and notes beside
            // their payloads. They belong to the installer as optional support, never as payload.
            foreach (var helper in paths.Where(LibraryContentPolicy.IsInstallerHelperFile))
                if (await store.FindByPathAsync(root.Id, helper, cancellationToken) is { } artifact)
                {
                    members.Add(new(artifact.Id, "support", members.Count, false, "repack helper file beside the installer"));
                    memberArtifacts.Add((artifact, "support"));
                }
            var missing = WindowsPackageAnalysis.MissingNumberedPayloads(payloads);
            var findings = missing.Select(x => $"Numbered installer payload {x} is missing.").ToList();
            if (primaries.Length == 0) findings.Add("No installer was found beside the repack payloads.");
            if (primaries.Length > 1) findings.Add("Multiple installer primaries were found; operator review is required.");
            var state = primaries.Length > 1 ? BundleState.Ambiguous : findings.Count > 0 ? BundleState.Incomplete : BundleState.Complete;
            var name = string.IsNullOrEmpty(directory.Key) ? Path.GetFileNameWithoutExtension(primaries.FirstOrDefault() ?? payloads[0]) : Path.GetFileName(directory.Key);
            var bundle = new Bundle(bundleId, BundleKind.WindowsInstaller, name, state, members, findings);
            await store.AddBundleAsync(bundle, cancellationToken);
            if (state == BundleState.Complete)
                foreach (var (member, role) in memberArtifacts)
                    await SettleMemberAsync(member, bundle, role, role == "support" ? MediaType.SupportFile : MediaType.WindowsPackage,
                        platform ?? member.Platform, Confidence.High, settled, cancellationToken);
            else if (state == BundleState.Incomplete)
                // Like a RAR set with a missing volume: the bundle's review asks the one question there
                // is, and a payload is not asked about on its own. Helpers stay support content.
                foreach (var (member, role) in memberArtifacts)
                    await SettleMemberAsync(member, bundle, role, role == "support" ? MediaType.SupportFile : null,
                        null, Confidence.Medium, settled, cancellationToken);
            if (HealthRules.EvaluateBundle(bundle) is { } bundleHealth)
                await store.AddFindingAsync(new(DeterministicGuid(bundleId, bundleHealth.Category, "bundle-health"), bundleHealth.Category, bundleHealth.Severity, bundleHealth.Message, null, bundleId, DateTimeOffset.UtcNow), cancellationToken);
            if (state is BundleState.Ambiguous or BundleState.Incomplete)
                await store.AddReviewAsync(new(ReviewIdentity.WindowsBundle(bundleId), state == BundleState.Ambiguous ? "Windows package role ambiguity" : "Incomplete bundle",
                    Severity.Warning, ReviewState.Open, System.Text.Json.JsonSerializer.Serialize(new { bundleId, primaries, payloads, findings }), DateTimeOffset.UtcNow), cancellationToken);
            else
                await store.ResolveSystemReviewAsync(ReviewIdentity.WindowsBundle(bundleId), ReviewIdentity.SystemBundleComplete, cancellationToken);
        }
    }

    /// <summary>
    /// Group scene-style multi-volume RAR sets (<c>name.rar</c>, <c>name.r00</c>..., <c>.sfv</c>,
    /// <c>.nfo</c>) into one <see cref="BundleKind.ArchiveGroup"/> per set.
    /// </summary>
    /// <remarks>
    /// The first volume must carry the RAR marker the classifier read from its header; a <c>.rar</c>
    /// without it is not treated as the head of a set. Volumes are never opened, extracted or changed.
    /// A gap in the volume numbering, a volume the checksum manifest lists but the folder lacks, a
    /// missing first volume or a volume without a RAR marker makes the set incomplete: one review is
    /// raised for the set and none for its individual files.
    /// </remarks>
    private async Task DetectArchiveSetsAsync(LibraryRoot root, IReadOnlyDictionary<string, string[]> directories, HashSet<Guid> settled, CancellationToken cancellationToken)
    {
        foreach (var directory in directories)
        {
            if (!directory.Value.Any(path => Path.GetExtension(path).Equals(".rar", StringComparison.OrdinalIgnoreCase) ||
                ArchiveSetAnalysis.ContinuationIndex(path) is not null))
                continue;
            string Relative(string fileName) => directory.Key.Length == 0 ? fileName : $"{directory.Key}/{fileName}";
            var present = directory.Value.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var set in ArchiveSetAnalysis.FindRarSets(directory.Value))
            {
                var first = set.FirstVolume is null ? null : await store.FindByPathAsync(root.Id, Relative(set.FirstVolume), cancellationToken);
                if (first is not null && !ArchiveSetAnalysis.IsRarSignature(first.Signature)) continue;
                var bundleId = DeterministicGuid(root.Id, Relative(set.Stem), "archive-set");
                var findings = new List<string>();
                var members = new List<BundleMember>();
                var volumes = new List<Artifact>();
                var sidecars = new List<(Artifact Artifact, string Role)>();
                if (first is null) findings.Add($"First volume {set.FirstVolumeName} is missing.");
                else
                {
                    members.Add(new(first.Id, "first-volume", 0, true, $"RAR marker {first.Signature}"));
                    volumes.Add(first);
                }
                foreach (var continuation in set.Continuations)
                    if (await store.FindByPathAsync(root.Id, Relative(continuation.FileName), cancellationToken) is { } volume)
                    {
                        members.Add(new(volume.Id, "continuation-volume", continuation.Index + 1, true,
                            $"volume {continuation.Index + 1} of the {set.Stem} set by name"));
                        volumes.Add(volume);
                        if (!ArchiveSetAnalysis.IsRarSignature(volume.Signature) && volume.State == ArtifactState.Present)
                            findings.Add($"Volume {continuation.FileName} does not carry a RAR marker.");
                    }
                var missing = new HashSet<string>(set.MissingVolumes, StringComparer.OrdinalIgnoreCase);
                foreach (var sidecar in set.Sidecars)
                {
                    if (await store.FindByPathAsync(root.Id, Relative(sidecar), cancellationToken) is not { } artifact) continue;
                    var manifest = Path.GetExtension(sidecar).Equals(".sfv", StringComparison.OrdinalIgnoreCase);
                    members.Add(new(artifact.Id, manifest ? "manifest" : "notes", members.Count + 1000, false,
                        manifest ? "checksum manifest beside the set" : "release notes beside the set"));
                    sidecars.Add((artifact, manifest ? "manifest" : "notes"));
                    if (manifest && artifact.Size <= MaxManifestBytes)
                        foreach (var listed in await ReadManifestAsync(root, artifact.RelativePath, cancellationToken))
                            if (!present.Contains(listed) && ArchiveSetAnalysis.IsVolumeOf(listed, set.Stem)) missing.Add(listed);
                }
                findings.AddRange(missing.Order(StringComparer.OrdinalIgnoreCase).Select(name => $"Volume {name} is missing."));
                var state = findings.Count == 0 ? BundleState.Complete : BundleState.Incomplete;
                var bundle = new Bundle(bundleId, BundleKind.ArchiveGroup, set.Stem, state, members, findings);
                await store.AddBundleAsync(bundle, cancellationToken);
                // A volume with its own RAR marker is already an archive. Any other volume is answered by
                // the set: there is nothing to ask about one slice of an archive that is not asked about all.
                foreach (var volume in volumes)
                    await SettleMemberAsync(volume, bundle, volume.Id == first?.Id ? "first-volume" : "continuation-volume", null, null,
                        Confidence.None, settled, cancellationToken);
                foreach (var (sidecar, role) in sidecars)
                    await SettleMemberAsync(sidecar, bundle, role, first is null ? null : MediaType.SupportFile, null,
                        state == BundleState.Complete ? Confidence.High : Confidence.Medium, settled, cancellationToken);
                if (HealthRules.EvaluateBundle(bundle) is { } bundleHealth)
                    await store.AddFindingAsync(new(DeterministicGuid(bundleId, bundleHealth.Category, "bundle-health"), bundleHealth.Category, bundleHealth.Severity, bundleHealth.Message, null, bundleId, DateTimeOffset.UtcNow), cancellationToken);
                if (state == BundleState.Incomplete)
                    await store.AddReviewAsync(new(ReviewIdentity.ArchiveSet(bundleId), "Incomplete bundle", Severity.Warning, ReviewState.Open,
                        System.Text.Json.JsonSerializer.Serialize(new { bundleId, directory = directory.Key, set.Stem, findings }), DateTimeOffset.UtcNow), cancellationToken);
                else
                    await store.ResolveSystemReviewAsync(ReviewIdentity.ArchiveSet(bundleId), ReviewIdentity.SystemBundleComplete, cancellationToken);
            }
        }
    }

    /// <summary>The largest checksum manifest that is read; a scene SFV lists a few hundred lines at most.</summary>
    private const long MaxManifestBytes = 1024 * 1024;

    private async Task<IReadOnlyList<string>> ReadManifestAsync(LibraryRoot root, string relativePath, CancellationToken cancellationToken)
    {
        await using var stream = await files.OpenReadAsync(root, relativePath, cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8, true, 4096, leaveOpen: false);
        return ArchiveSetAnalysis.ParseSfvNames(await reader.ReadToEndAsync(cancellationToken));
    }

    /// <summary>
    /// A title dumper's <c>metadata.json</c> beside a recognised Nintendo 3DS title, loose or in an
    /// archive the classifier placed on the 3DS, is support content of that title rather than unknown
    /// content of its own.
    /// </summary>
    private async Task DetectTitleSidecarsAsync(LibraryRoot root, IReadOnlyDictionary<string, string[]> directories, HashSet<Guid> settled, CancellationToken cancellationToken)
    {
        foreach (var directory in directories)
        {
            var sidecar = directory.Value.FirstOrDefault(LibraryContentPolicy.IsTitleMetadataSidecar);
            if (sidecar is null) continue;
            Artifact? title = null;
            foreach (var candidate in directory.Value.Where(path => path != sidecar))
                if (await store.FindByPathAsync(root.Id, candidate, cancellationToken) is { MediaType: MediaType.Rom or MediaType.Archive, Platform: "3ds", State: ArtifactState.Present } rom)
                { title = rom; break; }
            if (title is null || await store.FindByPathAsync(root.Id, sidecar, cancellationToken) is not { MediaType: MediaType.Unknown, State: ArtifactState.Present } metadata)
                continue;
            if (await store.GetArtifactOverrideAsync(metadata.Id, cancellationToken) is not null) continue;
            var evidence = new Evidence("content.role", $"title-metadata:{Path.GetFileName(title.RelativePath)}", "library-content-policy", "1",
                Confidence.High, DateTimeOffset.UtcNow);
            await store.ResolveSystemReviewAsync(ReviewIdentity.UnknownContent(metadata.Id), ReviewIdentity.SystemIgnored, cancellationToken);
            await store.UpsertArtifactAsync(metadata with
            {
                State = ArtifactState.Ignored,
                MediaType = MediaType.SupportFile,
                Platform = null,
                Confidence = Confidence.High,
                Version = metadata.Version + 1
            }, null, [evidence], cancellationToken);
            settled.Add(metadata.Id);
        }
    }

    /// <summary>
    /// Group the files of an extracted PlayStation 4/5 title folder, an <c>eboot.bin</c> with the
    /// title's <c>sce_sys</c> or <c>sce_module</c> folder beside it, into one
    /// <see cref="BundleKind.ExtractedTitle"/> with a single review for the folder.
    /// </summary>
    /// <remarks>
    /// Ludarium cannot verify that such a folder is complete or play it, so the bundle stays Unverified
    /// and the operator is asked once about the folder instead of once per file. Nothing is executed
    /// or read beyond the names the scan already observed.
    /// </remarks>
    private static readonly string[] TitleSystemFolders = ["sce_sys", "sce_module"];

    private async Task DetectExtractedTitlesAsync(LibraryRoot root, IReadOnlyDictionary<string, string[]> directories, HashSet<Guid> settled, CancellationToken cancellationToken)
    {
        var titleFolders = directories
            .Where(entry => entry.Value.Any(path => Path.GetFileName(path).Equals("eboot.bin", StringComparison.OrdinalIgnoreCase)))
            .Select(entry => entry.Key).ToArray();
        // A file belongs to the deepest title folder that holds it.
        bool coveredByOtherTitle(string path, string title) => titleFolders.Any(other =>
            other.Length > title.Length && path.StartsWith(other + "/", StringComparison.OrdinalIgnoreCase));
        foreach (var directory in directories)
        {
            var executable = directory.Value.FirstOrDefault(path => Path.GetFileName(path).Equals("eboot.bin", StringComparison.OrdinalIgnoreCase));
            if (executable is null) continue;
            var prefix = directory.Key.Length == 0 ? string.Empty : directory.Key + "/";
            var systemFolder = TitleSystemFolders.FirstOrDefault(folder =>
                directories.Keys.Any(key => key.Equals(prefix + folder, StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith(prefix + folder + "/", StringComparison.OrdinalIgnoreCase)));
            if (systemFolder is null || await store.FindByPathAsync(root.Id, executable, cancellationToken) is not { } eboot) continue;
            var bundleId = DeterministicGuid(root.Id, directory.Key, "extracted-title");
            var members = new List<BundleMember> { new(eboot.Id, "executable", 0, true, $"eboot.bin beside {systemFolder}") };
            var memberArtifacts = new List<Artifact> { eboot };
            // The title's data usually sits in folders below the executable, such as Media/.
            var titleFiles = directories
                .Where(entry => entry.Key.Equals(directory.Key, StringComparison.OrdinalIgnoreCase) ||
                    (prefix.Length == 0 || entry.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                .SelectMany(entry => entry.Value)
                .Where(path => path != executable && !coveredByOtherTitle(path, directory.Key) &&
                    LibraryContentPolicy.IdentifyNonGamePath(path) is null)
                .Order(StringComparer.Ordinal);
            foreach (var path in titleFiles)
                if (await store.FindByPathAsync(root.Id, path, cancellationToken) is { } artifact)
                {
                    members.Add(new(artifact.Id, "title data", members.Count, false, "file in the title folder"));
                    memberArtifacts.Add(artifact);
                }
            var title = directory.Key.Length == 0 ? root.Name : Path.GetFileName(directory.Key);
            var bundle = new Bundle(bundleId, BundleKind.ExtractedTitle, title, BundleState.Unverified, members,
                ["Extracted console title folder; Ludarium cannot verify its completeness or play it."]);
            await store.AddBundleAsync(bundle, cancellationToken);
            foreach (var member in memberArtifacts)
                await SettleMemberAsync(member, bundle, member.Id == eboot.Id ? "executable" : "title data", null, null,
                    Confidence.None, settled, cancellationToken);
            await store.AddReviewAsync(new(ReviewIdentity.ExtractedTitle(bundleId), "Extracted console title", Severity.Notice, ReviewState.Open,
                System.Text.Json.JsonSerializer.Serialize(new { bundleId, directory = directory.Key, platform = eboot.Platform, files = members.Count }),
                DateTimeOffset.UtcNow), cancellationToken);
        }
    }

    /// <summary>
    /// Answer the unknown-content question of a bundle member by its role in the bundle.
    /// </summary>
    /// <remarks>
    /// Only a present artifact that is still Unknown and carries no operator override is touched.
    /// With a <paramref name="mediaType"/> the member is classified, with a <c>bundle.member</c>
    /// evidence record naming the bundle and role; support content is ignored like any other support
    /// file. Without one the artifact stays Unknown and its question is answered by the bundle's own
    /// review instead.
    /// </remarks>
    private async Task SettleMemberAsync(Artifact member, Bundle bundle, string role, MediaType? mediaType, string? platform,
        Confidence confidence, HashSet<Guid> settled, CancellationToken cancellationToken)
    {
        if (member.State != ArtifactState.Present || member.MediaType != MediaType.Unknown) return;
        if (await store.GetArtifactOverrideAsync(member.Id, cancellationToken) is not null) return;
        settled.Add(member.Id);
        if (mediaType is null)
        {
            await store.ResolveSystemReviewAsync(ReviewIdentity.UnknownContent(member.Id), ReviewIdentity.SystemCoveredByBundle, cancellationToken);
            return;
        }
        var support = mediaType == MediaType.SupportFile;
        var evidence = new Evidence("bundle.member", $"{bundle.Kind}:{role}:{bundle.Id:N}", "bundle-membership", "1",
            confidence, DateTimeOffset.UtcNow);
        await store.ResolveSystemReviewAsync(ReviewIdentity.UnknownContent(member.Id),
            support ? ReviewIdentity.SystemIgnored : ReviewIdentity.SystemReclassified, cancellationToken);
        await store.UpsertArtifactAsync(member with
        {
            State = support ? ArtifactState.Ignored : ArtifactState.Present,
            MediaType = mediaType.Value,
            Platform = support ? null : platform,
            Confidence = confidence,
            Version = member.Version + 1
        }, null, [evidence], cancellationToken);
    }

    private static Guid DeterministicGuid(Guid scope, string value, string kind) => ReviewIdentity.Deterministic(scope, value, kind);

    private async Task<bool> IsStillPresentAsync(LibraryRoot root, Artifact candidate, HashSet<string> observed, CancellationToken cancellationToken)
    {
        if (observed.Contains(candidate.RelativePath)) return true;
        if (candidate.State != ArtifactState.Present) return false;
        try
        {
            await using var stream = await files.OpenReadAsync(root, candidate.RelativePath, cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Unreadable is not proof of absence; keep the records apart rather than guess.
            return true;
        }
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;
}
