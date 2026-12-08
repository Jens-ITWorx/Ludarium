using System.Text;
using System.Security.Cryptography;
using Ludarium.Domain;

namespace Ludarium.Application;

public sealed class ScanCoordinator(ILudariumStore store, IReadOnlyLibraryFileSystem files) : IScanCoordinator
{
    public Task<ScanRun> RequestAsync(Guid libraryId, ScanMode mode, string? idempotencyKey, CancellationToken cancellationToken) =>
        store.CreateScanAsync(libraryId, mode, idempotencyKey, cancellationToken);

    public async Task CancelAsync(Guid scanId, CancellationToken cancellationToken)
    {
        var scan = await store.GetScanAsync(scanId, cancellationToken) ?? throw new KeyNotFoundException("Scan not found.");
        if (scan.State is ScanState.Completed or ScanState.Cancelled or ScanState.Failed) return;
        await store.UpdateScanAsync(scan with { CancellationRequested = true, State = ScanState.Cancelling, Stage = "Cancelling" }, cancellationToken);
    }

    public async Task ExecuteAsync(Guid scanId, CancellationToken cancellationToken)
    {
        var scan = await store.GetScanAsync(scanId, cancellationToken) ?? throw new KeyNotFoundException("Scan not found.");
        if (scan.State is ScanState.Completed or ScanState.Cancelled) return;
        var root = await store.GetLibraryAsync(scan.LibraryId, cancellationToken) ?? throw new InvalidOperationException("Library no longer exists.");
        try
        {
            if (!root.Enabled)
                throw new InvalidOperationException("Scan stopped: this library is dormant. Enable it before scanning.");
            scan = scan with { State = ScanState.Verifying, Stage = "Verifying root", StartedAt = scan.StartedAt ?? DateTimeOffset.UtcNow };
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
            var observed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await foreach (var file in files.EnumerateAsync(root, cancellationToken))
            {
                var latest = await store.GetScanAsync(scanId, cancellationToken);
                while (latest?.State == ScanState.Paused)
                {
                    await Task.Delay(500, cancellationToken);
                    latest = await store.GetScanAsync(scanId, cancellationToken);
                }
                if (latest?.CancellationRequested == true)
                {
                    await store.UpdateScanAsync(latest with { State = ScanState.Cancelled, Stage = "Cancelled", FinishedAt = DateTimeOffset.UtcNow }, cancellationToken);
                    return;
                }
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
                    scan = scan with { ItemsCompleted = scan.ItemsCompleted + 1, BytesCompleted = scan.BytesCompleted + file.Size };
                    if (scan.ItemsCompleted % 250 == 0) await store.UpdateScanAsync(scan, cancellationToken);
                    continue;
                }
                var unchanged = existing is not null && existing.Size == file.Size && existing.ModifiedAt == file.ModifiedAt && existing.ContentBlobId is not null;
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
                    if (scan.Mode == ScanMode.Integrity || (scan.Mode != ScanMode.Quick && root.HashPolicy != HashPolicy.OnDemand))
                        hashes = await ArtifactAnalysis.HashAsync(stream, root.HashPolicy == HashPolicy.CatalogCompatible, cancellationToken);

                    var moved = hashes is null ? null : await store.FindByHashAsync(root.Id, file.Size, hashes.Sha256, cancellationToken);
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
                    if (HealthRules.EvaluateArtifact(artifact) is { } artifactHealth)
                        await store.AddFindingAsync(new(DeterministicGuid(artifact.Id, artifactHealth.Category, "artifact-health"), artifactHealth.Category, artifactHealth.Severity, artifactHealth.Message, artifact.Id, null, DateTimeOffset.UtcNow), cancellationToken);
                    if (classification.MediaType == MediaType.Unknown)
                        await store.AddReviewAsync(new(DeterministicGuid(artifact.Id, "unknown-review"), "Unknown content", Severity.Notice, ReviewState.Open,
                            System.Text.Json.JsonSerializer.Serialize(new { artifact.Id, artifact.RelativePath }), DateTimeOffset.UtcNow), cancellationToken);
                }
                scan = scan with
                {
                    ItemsCompleted = scan.ItemsCompleted + 1,
                    BytesCompleted = scan.BytesCompleted + file.Size,
                    Checkpoint = file.RelativePath,
                    Stage = "Classifying and hashing"
                };
                await store.UpdateScanAsync(scan, cancellationToken);
            }
            await DetectDescriptorBundlesAsync(root, observed, cancellationToken);
            await DetectWindowsBundlesAsync(root, observed, cancellationToken);
            // Missing reconciliation is only reached after positive root verification and complete traversal.
            var deleted = await store.MarkMissingExceptAsync(root.Id, observed, DateTimeOffset.UtcNow, cancellationToken);
            scan = scan with { DeletedItems = deleted };
            await store.SynchronizeDiscoveredGamesAsync(root.Id, cancellationToken);
            await store.ReconcileWishlistAsync("scan-reconciliation", cancellationToken);
            await store.UpdateScanAsync(scan with { State = ScanState.Completed, Stage = "Complete", FinishedAt = DateTimeOffset.UtcNow }, cancellationToken);
            await store.EnqueueJobAsync("ArtworkEnrichment", "{}", $"artwork:scan:{scan.Id:N}", cancellationToken);
            await store.EnqueueJobAsync("MetadataEnrichment", "{}", $"metadata:scan:{scan.Id:N}", cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await store.UpdateScanAsync(scan with { State = ScanState.Cancelled, Stage = "Cancelled", FinishedAt = DateTimeOffset.UtcNow }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            await store.UpdateScanAsync(scan with { State = ScanState.Failed, Stage = "Failed", Error = ex.Message, FinishedAt = DateTimeOffset.UtcNow }, CancellationToken.None);
        }
    }

    private async Task DetectDescriptorBundleAsync(LibraryRoot root, Artifact artifact, CancellationToken cancellationToken)
    {
        var ext = Path.GetExtension(artifact.RelativePath);
        if (!ext.Equals(".cue", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".m3u", StringComparison.OrdinalIgnoreCase)) return;
        await using var stream = await files.OpenReadAsync(root, artifact.RelativePath, cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8, true, 4096, leaveOpen: false);
        var text = await reader.ReadToEndAsync(cancellationToken);
        var refs = ext.Equals(".cue", StringComparison.OrdinalIgnoreCase) ? ArtifactAnalysis.ParseCueReferences(text) : ArtifactAnalysis.ParseM3uReferences(text);
        var members = new List<BundleMember> { new(artifact.Id, "descriptor", 0, true, "explicit descriptor") };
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
            else members.Add(new(target.Id, ext.Equals(".m3u", StringComparison.OrdinalIgnoreCase) ? "disc" : "track", sequence++, true, reference));
        }
        var onlyConvertibleEcm = findings.Count > 0 && findings.All(finding =>
            finding.StartsWith("Referenced track is present as legacy ECM content", StringComparison.Ordinal));
        var state = findings.Count == 0 ? BundleState.Complete
            : onlyConvertibleEcm ? BundleState.CompleteWithWarnings : BundleState.Incomplete;
        var bundleId = DeterministicGuid(root.Id, artifact.RelativePath, "descriptor-bundle");
        var bundle = new Bundle(bundleId, ext.Equals(".cue", StringComparison.OrdinalIgnoreCase) ? BundleKind.CueBin : BundleKind.MultiDisc,
            Path.GetFileNameWithoutExtension(artifact.RelativePath), state, members, findings);
        await store.AddBundleAsync(bundle, cancellationToken);
        if (HealthRules.EvaluateBundle(bundle) is { } bundleHealth)
            await store.AddFindingAsync(new(DeterministicGuid(bundleId, bundleHealth.Category, "bundle-health"), bundleHealth.Category, bundleHealth.Severity, bundleHealth.Message, null, bundleId, DateTimeOffset.UtcNow), cancellationToken);
        if (state == BundleState.Incomplete)
            await store.AddReviewAsync(new(DeterministicGuid(bundleId, "incomplete-review"), "Incomplete bundle", Severity.Warning, ReviewState.Open,
                System.Text.Json.JsonSerializer.Serialize(new { artifact.Id, findings }), DateTimeOffset.UtcNow), cancellationToken);
    }

    private async Task DetectDescriptorBundlesAsync(LibraryRoot root, IReadOnlySet<string> observed, CancellationToken cancellationToken)
    {
        foreach (var path in observed.Where(x => Path.GetExtension(x).Equals(".cue", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(x).Equals(".m3u", StringComparison.OrdinalIgnoreCase)))
            if (await store.FindByPathAsync(root.Id, path, cancellationToken) is { } artifact)
                await DetectDescriptorBundleAsync(root, artifact, cancellationToken);
    }

    private async Task DetectWindowsBundlesAsync(LibraryRoot root, IReadOnlySet<string> observed, CancellationToken cancellationToken)
    {
        var groups = observed.GroupBy(x => (Path.GetDirectoryName(x) ?? string.Empty).Replace('\\', '/'), StringComparer.OrdinalIgnoreCase);
        foreach (var directory in groups)
        {
            var paths = directory.Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var primaries = paths.Where(x => (Path.GetExtension(x).Equals(".exe", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(x).Equals(".msi", StringComparison.OrdinalIgnoreCase)) &&
                (Path.GetFileNameWithoutExtension(x).Contains("setup", StringComparison.OrdinalIgnoreCase) || Path.GetFileNameWithoutExtension(x).Contains("install", StringComparison.OrdinalIgnoreCase))).ToArray();
            var payloads = paths.Where(x => new[] { ".bin", ".cab", ".dat" }.Contains(Path.GetExtension(x), StringComparer.OrdinalIgnoreCase)).ToArray();
            if (primaries.Length == 0 || payloads.Length == 0) continue;
            var bundleId = DeterministicGuid(root.Id, directory.Key, "windows-installer");
            var members = new List<BundleMember>();
            foreach (var primary in primaries)
                if (await store.FindByPathAsync(root.Id, primary, cancellationToken) is { } artifact)
                    members.Add(new(artifact.Id, "bootstrapper", members.Count, true, "installer filename and neighboring payloads"));
            foreach (var payload in payloads)
                if (await store.FindByPathAsync(root.Id, payload, cancellationToken) is { } artifact)
                    members.Add(new(artifact.Id, "required payload", members.Count, true, "same-directory installer payload pattern"));
            var missing = WindowsPackageAnalysis.MissingNumberedPayloads(payloads);
            var findings = missing.Select(x => $"Numbered installer payload {x} is missing.").ToList();
            if (primaries.Length > 1) findings.Add("Multiple installer primaries were found; operator review is required.");
            var state = primaries.Length > 1 ? BundleState.Ambiguous : findings.Count > 0 ? BundleState.Incomplete : BundleState.Complete;
            var bundle = new Bundle(bundleId, BundleKind.WindowsInstaller, string.IsNullOrEmpty(directory.Key) ? Path.GetFileNameWithoutExtension(primaries[0]) : Path.GetFileName(directory.Key), state, members, findings);
            await store.AddBundleAsync(bundle, cancellationToken);
            if (HealthRules.EvaluateBundle(bundle) is { } bundleHealth)
                await store.AddFindingAsync(new(DeterministicGuid(bundleId, bundleHealth.Category, "bundle-health"), bundleHealth.Category, bundleHealth.Severity, bundleHealth.Message, null, bundleId, DateTimeOffset.UtcNow), cancellationToken);
            if (state is BundleState.Ambiguous or BundleState.Incomplete)
                await store.AddReviewAsync(new(DeterministicGuid(bundleId, "bundle-review"), state == BundleState.Ambiguous ? "Windows package role ambiguity" : "Incomplete bundle",
                    Severity.Warning, ReviewState.Open, System.Text.Json.JsonSerializer.Serialize(new { bundleId, primaries, payloads, findings }), DateTimeOffset.UtcNow), cancellationToken);
        }
    }

    private static Guid DeterministicGuid(Guid scope, string value, string kind) => new(SHA256.HashData(Encoding.UTF8.GetBytes($"{scope:N}|{kind}|{value}"))[..16]);
    private static Guid DeterministicGuid(Guid scope, string kind) => DeterministicGuid(scope, string.Empty, kind);

    private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;
}
