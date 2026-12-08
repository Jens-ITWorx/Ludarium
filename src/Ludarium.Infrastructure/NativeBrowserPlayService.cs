using System.Security.Cryptography;
using System.Text;
using Ludarium.Application;
using Ludarium.Domain;

namespace Ludarium.Infrastructure;

/// <summary>
/// Creates short-lived, capability-scoped browser sessions. The service never accepts a source path
/// from the browser: a session is always resolved back to the exact scan-derived artifact link.
/// </summary>
public sealed class NativeBrowserPlayService(
    IBrowserPlayStore store,
    ILudariumStore catalog,
    IReadOnlyLibraryFileSystem files,
    bool emulatorAssetsAvailable,
    int maximumConcurrentSessions = 2,
    IFirmwareStore? firmwareStore = null,
    FirmwareVaultFileStore? firmwareFiles = null) : IBrowserPlayService
{
    private readonly int maximumConcurrentSessions = Math.Clamp(maximumConcurrentSessions, 1, 8);

    public async Task<BrowserPlayCapability> GetCapabilityAsync(Guid gameId, CancellationToken ct)
    {
        var candidate = await store.GetBrowserPlayCandidateAsync(gameId, ct);
        var capability = BrowserPlayPolicy.Evaluate(candidate, configured: true, emulatorAssetsAvailable,
            DateTimeOffset.UtcNow);
        if (candidate is not null && capability.Available && IsN64Zip(candidate))
        {
            var validation = await ValidateN64ZipAsync(candidate, ct);
            if (validation is not N64ZipValidation.Valid)
                capability = capability with
                {
                    Available = false,
                    State = validation is N64ZipValidation.SourceUnavailable
                        ? BrowserPlayState.MissingRom
                        : BrowserPlayState.UnsupportedFormat,
                    Message = validation is N64ZipValidation.SourceUnavailable
                        ? "The scan-derived ROM is no longer present or readable. Run a quick scan to reconcile the library."
                        : "The N64 ZIP must contain exactly one bounded ROM with a verified N64 header."
                };
        }
        if (candidate is not null && capability.Available && DiscSetArchive.IsDescriptor(candidate.RelativePath) &&
            await ResolveDiscSetAsync(candidate, ct) is null)
            capability = capability with
            {
                Available = false,
                State = BrowserPlayState.UnsupportedFormat,
                Message = DiscSetArchive.IsPlaylist(candidate.RelativePath)
                    ? "The playlist does not resolve to a complete, bounded set of present read-only discs."
                    : "The CUE sheet does not resolve to a complete, bounded set of present read-only track files."
            };
        return capability with
        { GameId = candidate?.GameId ?? gameId };
    }

    public async Task<BrowserPlayLaunch> StartAsync(Guid gameId, string actor, CancellationToken ct)
    {
        var candidate = await store.GetBrowserPlayCandidateAsync(gameId, ct)
            ?? throw new KeyNotFoundException("No unique present ROM is linked to this game.");
        var capability = BrowserPlayPolicy.Evaluate(candidate, configured: true, emulatorAssetsAvailable,
            DateTimeOffset.UtcNow);
        if (capability.Available && IsN64Zip(candidate))
        {
            var validation = await ValidateN64ZipAsync(candidate, ct);
            if (validation is N64ZipValidation.SourceUnavailable)
                throw new ResourceConflictException("The scan-derived ROM is no longer present or readable. Run a quick scan to reconcile the library.");
            if (validation is not N64ZipValidation.Valid)
                throw new ResourceConflictException("The N64 ZIP must contain exactly one bounded ROM with a verified N64 header.");
        }
        if (capability.Available && DiscSetArchive.IsDescriptor(candidate.RelativePath) &&
            await ResolveDiscSetAsync(candidate, ct) is null)
            throw new ResourceConflictException(DiscSetArchive.IsPlaylist(candidate.RelativePath)
                ? "The playlist does not resolve to a complete, bounded set of present read-only discs."
                : "The CUE sheet does not resolve to a complete, bounded set of present read-only track files.");
        if (!capability.Available) throw new ResourceConflictException(capability.Message);
        if (await store.CountActiveBrowserPlaySessionsAsync(DateTimeOffset.UtcNow, ct) >= maximumConcurrentSessions)
            throw new ResourceConflictException("Browser-play capacity is currently in use. Exit another session and try again.");

        var platform = BrowserPlayPolicy.GetPlatform(candidate.Platform)!;
        var id = Guid.NewGuid();
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        var firmwareQuery = await HasBrowserFirmwareAsync(platform.Platform, ct) ? "&firmware=1" : string.Empty;
        var playerPage = platform.Core switch
        {
            "playjs" => "/ps2-player.html",
            "n64wasm" => "/n64-player.html",
            _ => "/player.html"
        };
        var emulator = BrowserPlayPolicy.EmulatorName(platform.Core);
        var safeLaunchUrl = $"{playerPage}?session={id:D}&core={Uri.EscapeDataString(platform.Core)}&name={Uri.EscapeDataString(candidate.GameTitle)}{firmwareQuery}";
        var stored = new BrowserPlaySession(id, gameId, candidate.ArtifactId, PlaySessionState.Ready,
            platform.Platform, emulator, platform.Core, safeLaunchUrl, Sha256(secret), now,
            now.AddHours(2));
        await store.SaveBrowserPlaySessionAsync(stored, actor, ct);

        // The capability secret lives in the fragment so it is never sent with the initial page request
        // or persisted in the database. player.js forwards it only to the scoped content endpoint.
        var launch = stored with { LaunchUrl = $"{safeLaunchUrl}#token={secret}", TokenHash = string.Empty };
        return new(launch, secret);
    }

    public async Task<BrowserPlaySession?> GetSessionAsync(Guid sessionId, CancellationToken ct)
    {
        var session = await store.GetBrowserPlaySessionAsync(sessionId, ct);
        if (session is null) return null;
        if (IsOpen(session.State) && session.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            await store.EndBrowserPlaySessionAsync(session.Id, PlaySessionState.Expired, "system", "expired",
                "Session expired.", ct);
            return session with
            {
                State = PlaySessionState.Expired,
                EndedAt = DateTimeOffset.UtcNow,
                ErrorCode = "expired",
                ErrorMessage = "Session expired.",
                TokenHash = string.Empty
            };
        }
        return session with { TokenHash = string.Empty };
    }

    public async Task<BrowserPlayContent?> OpenContentAsync(Guid sessionId, string token, CancellationToken ct)
    {
        var source = await AuthorizeSourceAsync(sessionId, token, ct);
        if (source is null) return null;

        if (DiscSetArchive.IsDescriptor(source.Details.Artifact.RelativePath))
        {
            var set = await ResolveDiscSetAsync(source.Details, source.Session.Platform, ct);
            return set is null ? null : DiscSetArchive.Open(set, files, source.Details.Library, ct);
        }
        var content = await files.OpenReadAsync(source.Details.Library, source.Details.Artifact.RelativePath, ct);
        if (source.Session.Platform.Equals("n64", StringComparison.OrdinalIgnoreCase) &&
            Path.GetExtension(source.Details.Artifact.RelativePath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            return await N64ZipRom.OpenAsync(content, ct);
        return new(content, BrowserPlayPolicy.SafeFileName(source.Details.Artifact.RelativePath),
            source.Details.Artifact.Size, source.Details.Artifact.Sha256);
    }

    public async Task<FirmwareContent?> OpenFirmwareAsync(Guid sessionId, string token, CancellationToken ct)
    {
        var session = await AuthorizeAsync(sessionId, token, ct);
        if (session is null || firmwareStore is null || firmwareFiles is null) return null;
        FirmwareRequirement requirement;
        try { requirement = FirmwarePolicy.Get(session.Platform, "bios"); }
        catch (FirmwareValidationException) { return null; }
        if (!requirement.BrowserDelivery) return null;
        var asset = await firmwareStore.GetSelectedFirmwareAssetAsync(requirement.Platform, requirement.Slot, ct);
        return asset is null ? null : await firmwareFiles.OpenAsync(asset, ct);
    }

    public async Task<AuthorizedBrowserPlaySource?> AuthorizeSourceAsync(Guid sessionId, string token,
        CancellationToken ct)
    {
        var session = await AuthorizeAsync(sessionId, token, ct);
        if (session is null) return null;
        var candidate = await store.GetBrowserPlayCandidateAsync(session.GameId, ct);
        var capability = BrowserPlayPolicy.Evaluate(candidate, true, emulatorAssetsAvailable, DateTimeOffset.UtcNow);
        if (candidate is null || candidate.ArtifactId != session.ArtifactId || !capability.Available ||
            !string.Equals(capability.Core, session.Core, StringComparison.OrdinalIgnoreCase)) return null;
        var details = await catalog.GetArtifactDetailsAsync(session.ArtifactId, ct);
        if (details is null || details.Library.Id == Guid.Empty || details.Library.IsReadOnly != true ||
            details.Artifact.State is not ArtifactState.Present || details.Artifact.Size != candidate.Size ||
            !details.Artifact.RelativePath.Equals(candidate.RelativePath, StringComparison.Ordinal)) return null;
        if (IsN64Zip(candidate) && await ValidateN64ZipAsync(candidate, details, ct) is not N64ZipValidation.Valid) return null;
        if (DiscSetArchive.IsDescriptor(details.Artifact.RelativePath) &&
            await ResolveDiscSetAsync(details, session.Platform, ct) is null) return null;
        return new(session, details);
    }

    public async Task<BrowserPlaySession?> AuthorizeAsync(Guid sessionId, string token, CancellationToken ct)
    {
        var session = await store.GetBrowserPlaySessionAsync(sessionId, ct);
        return session is not null && IsOpen(session.State) && session.ExpiresAt > DateTimeOffset.UtcNow &&
            MatchesToken(token, session.TokenHash) ? session with { TokenHash = string.Empty } : null;
    }

    public Task CancelAsync(Guid sessionId, string actor, CancellationToken ct) =>
        store.EndBrowserPlaySessionAsync(sessionId, PlaySessionState.Cancelled, actor, "cancelled",
            "Exited by the operator.", ct);

    private async Task<bool> HasBrowserFirmwareAsync(string platform, CancellationToken ct)
    {
        if (firmwareStore is null) return false;
        FirmwareRequirement requirement;
        try { requirement = FirmwarePolicy.Get(platform, "bios"); }
        catch (FirmwareValidationException) { return false; }
        return requirement.BrowserDelivery &&
            await firmwareStore.GetSelectedFirmwareAssetAsync(requirement.Platform, requirement.Slot, ct) is not null;
    }

    /// <summary>
    /// Resolve a linked CUE sheet or M3U playlist to its complete set. The platform's own size limit
    /// bounds the whole game, not just the descriptor, so an oversized or incomplete set never
    /// becomes playable.
    /// </summary>
    private async Task<DiscSet?> ResolveDiscSetAsync(BrowserPlayCandidate candidate, CancellationToken ct)
    {
        var details = await catalog.GetArtifactDetailsAsync(candidate.ArtifactId, ct);
        return details is null ? null : await ResolveDiscSetAsync(details, candidate.Platform, ct);
    }

    private async Task<DiscSet?> ResolveDiscSetAsync(ArtifactDetails details, string platform, CancellationToken ct)
    {
        if (details.Library.IsReadOnly != true || details.Artifact.State is not ArtifactState.Present) return null;
        var maximum = BrowserPlayPolicy.GetPlatform(platform)?.MaximumBytes ?? BrowserPlayPolicy.MaximumRomBytes;
        return await DiscSetArchive.ResolveAsync(files, details.Library, details.Artifact.RelativePath,
            details.Artifact.Size, maximum, ct);
    }

    private static bool IsN64Zip(BrowserPlayCandidate candidate) =>
        candidate.Platform.Equals("n64", StringComparison.OrdinalIgnoreCase) &&
        Path.GetExtension(candidate.RelativePath).Equals(".zip", StringComparison.OrdinalIgnoreCase);

    private enum N64ZipValidation { Valid, Invalid, SourceUnavailable }

    private async Task<N64ZipValidation> ValidateN64ZipAsync(BrowserPlayCandidate candidate, CancellationToken ct)
    {
        var details = await catalog.GetArtifactDetailsAsync(candidate.ArtifactId, ct);
        return details is null ? N64ZipValidation.Invalid : await ValidateN64ZipAsync(candidate, details, ct);
    }

    private async Task<N64ZipValidation> ValidateN64ZipAsync(BrowserPlayCandidate candidate, ArtifactDetails details,
        CancellationToken ct)
    {
        if (details.Library.IsReadOnly != true || details.Artifact.State is not ArtifactState.Present ||
            details.Artifact.Size != candidate.Size ||
            !details.Artifact.RelativePath.Equals(candidate.RelativePath, StringComparison.Ordinal))
            return N64ZipValidation.Invalid;
        try
        {
            await using var archive = await files.OpenReadAsync(details.Library, details.Artifact.RelativePath, ct);
            return await N64ZipRom.ValidateAsync(archive, ct)
                ? N64ZipValidation.Valid
                : N64ZipValidation.Invalid;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or
            UnauthorizedAccessException)
        {
            return N64ZipValidation.SourceUnavailable;
        }
    }

    private static bool IsOpen(PlaySessionState state) => state is
        PlaySessionState.Starting or PlaySessionState.Ready or PlaySessionState.Active;

    private static bool MatchesToken(string value, string expectedHash)
    {
        if (string.IsNullOrWhiteSpace(value) || expectedHash.Length != 64) return false;
        var actual = Encoding.ASCII.GetBytes(Sha256(value));
        var expected = Encoding.ASCII.GetBytes(expectedHash);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
